// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Help;
using System.Text;

using idunno.Bluesky.BotSdk;
using idunno.Bluesky.BotSdk.DataProviders;

using MaddyBot;

using BotOptions = MaddyBot.BotOptions;

// Use UTF-8 for replies and diagnostics, including emoji, both in the terminal and when
// output is redirected. A program reading redirected output must decode it as UTF-8 too.
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

if (!Console.IsOutputRedirected)
{
    Console.Title = $"MaddyBot v{ThisAssembly.AssemblyInformationalVersion}";
}

DateTimeOffset startedAt = DateTimeOffset.UtcNow;

// Handle help and invalid commands before loading secrets or connecting to dependencies.
// Arguments not owned by this command are passed to ASP.NET Core's configuration provider.
Option<string> lookbackOption = new("--lookback")
{
    Description = "Once, skip unprocessed replay history older than this duration (for example 30m). Never rewind; retain queued actions."
};
Option<bool> doctorOption = new("--doctor")
{
    Description = "Validate configuration and database connectivity without initializing storage or starting workers."
};
Option<bool> backfillLabelsOption = new("--backfill-labels")
{
    Description = "Read the configured naughty-step list and preview or apply account labels without opening the bot database."
};
Option<bool> applyLabelBackfillOption = new("--apply-label-backfill")
{
    Description = "Apply account labels instead of the default dry run; requires --backfill-labels."
};
RootCommand command = new("Bluesky Watcher, Reply Guy, and optional labeler client")
{
    lookbackOption,
    doctorOption,
    backfillLabelsOption,
    applyLabelBackfillOption
};
command.TreatUnmatchedTokensAsErrors = false;

ParseResult parsed = command.Parse(args);

if (parsed.Errors.Count > 0 ||
    parsed.GetResult(command.Options.OfType<HelpOption>().Single()) is not null ||
    command.Options.OfType<VersionOption>().Any(option => parsed.GetResult(option) is not null))
{
    Environment.ExitCode = parsed.Invoke();

    return;
}

DateTimeOffset? cutoff = null;

if (parsed.GetValue(lookbackOption) is string lookback)
{
    try
    {
        // Fix the cutoff at invocation time. Ownership waits and retries must not keep moving it forward.
        cutoff = DateTimeOffset.UtcNow - BotHosting.ParseLookback(lookback);
    }
    catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException)
    {
        Console.Error.WriteLine(exception.Message);
        Environment.ExitCode = 2;

        return;
    }
}

WebApplicationBuilder builder = WebApplication.CreateBuilder([.. parsed.UnmatchedTokens]);

BotOptions options = builder.Configuration.GetRequiredSection("Bot").Get<BotOptions>()
    ?? throw new InvalidOperationException("The Bot configuration section is required.");

// Reject unsafe configuration at startup, rather than halfway through consuming durable work.
options.Validate();

if (parsed.GetValue(applyLabelBackfillOption) && !parsed.GetValue(backfillLabelsOption))
{
    Console.Error.WriteLine("--apply-label-backfill requires --backfill-labels.");
    Environment.ExitCode = 2;

    return;
}

if (parsed.GetValue(backfillLabelsOption))
{
    if (!Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Run scripts\\backfill-labels.ps1 to enter the app password in its paste-enabled dialog.");
        Environment.ExitCode = 2;

        return;
    }

    string password = await Console.In.ReadLineAsync()
        ?? throw new InvalidOperationException("The backfill password was not supplied through the secure input pipe.");
    using CancellationTokenSource cancellation = new();
    ConsoleCancelEventHandler cancelHandler = HandleBackfillCancel;
    Console.CancelKeyPress += cancelHandler;

    void HandleBackfillCancel(object? sender, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    }

    try
    {
        using ILoggerFactory loggerFactory = LoggerFactory.Create(logging =>
            BotHosting.ConfigureConsoleLogging(logging));
        await LabelBackfill.RunAsync(
            options,
            password,
            parsed.GetValue(applyLabelBackfillOption),
            loggerFactory.CreateLogger("MaddyBot.LabelBackfill"),
            cancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
        password = string.Empty;
    }

    return;
}

string connectionString = PostgreSqlBotStorageExtensions.CreateConnectionString(
    builder.Configuration,
    builder.Environment.IsDevelopment(),
    applicationName: "maddyBot");

BotHosting.ConfigureConsoleLogging(builder.Logging);

builder.Services.AddSingleton(new ActionStatistics(startedAt));
// Register the same packaged runtime and storage for doctor mode and normal hosting.
// CUSTOMIZE HTTP IDENTITY: change "maddyBot/1.0" to your bot's name and version,
// not its account handle or credentials.
builder.Services.AddMaddyBot(
    options,
    httpUserAgent: "maddyBot/1.0",
    connectionString,
    lookbackCutoff: cutoff);

if (parsed.GetValue(doctorOption))
{
    await using WebApplication doctorApp = builder.Build();
    IDatabaseProvider database = doctorApp.Services.GetRequiredService<IDatabaseProvider>();
    if (database is not IBotDatabaseDiagnostics diagnostics)
    {
        throw new InvalidOperationException("The registered database provider does not support the doctor connection check.");
    }
    await diagnostics.CheckConnectionAsync(CancellationToken.None);
    ILogger logger = doctorApp.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MaddyBot.Doctor");
    logger.LogInformation("Doctor check passed. Configuration is valid and the database is reachable; storage was not initialized and workers were not started.");

    return;
}

// Three background workers keep the bot running. The flow for a matching post is:
// Jetstream -> ReaderWorker -> PostgreSQL's reply_work table -> SenderWorker -> Bluesky/labeler.
//
// The database is the hand-off between reading and sending, not an in-memory queue. If the
// process stops after saving an action but before sending it, the next run can find that work.
// Reading and sending run independently, so waiting for permission to send more actions
// does not stop us reading new posts and saving the work we need to send.

// OwnershipWorker initializes storage and renews permission to work (a "lease"). Only the
// chosen process reads or sends during deployment overlap. ReaderWorker saves complete actions
// and replay progress; SenderWorker sends them later and reconciles uncertain writes.
// MaddyReplyPolicy is the sample-specific choice of which posts deserve which actions.

await using WebApplication app = builder.Build();

app.MapGet(
    "/",
    (HttpContext context, ActionStatistics statistics, BotReplayProgress progress, TimeProvider time) =>
    {
        ReplayProgressSnapshot snapshot = progress.Snapshot;
        bool html = StatusPage.PrefersHtml(context.Request.GetTypedHeaders().Accept);
        context.Response.Headers.Vary = "Accept";

        return Results.Text(
            html
                ? StatusPage.RenderHtml(statistics, snapshot.WitnessedAt, snapshot.ObservedAt, time.GetUtcNow())
                : StatusPage.Render(statistics, snapshot.WitnessedAt, snapshot.ObservedAt, time.GetUtcNow()),
            contentType: html ? "text/html" : "text/plain",
            contentEncoding: Encoding.UTF8);
    });

// Probes only inspect memory. Calling a dependency here would make outages slow the probe
// and could cause restart loops even while the workers are actively recovering.
app.MapBlueskyBotHealthEndpoints();
app.MapBlueskyBotMetricsEndpoint();

await app.RunAsync();