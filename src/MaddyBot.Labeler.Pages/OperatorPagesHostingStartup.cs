// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using MaddyBot.Labeler.Pages;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;

[assembly: HostingStartup(typeof(OperatorPagesHostingStartup))]

namespace MaddyBot.Labeler.Pages;

/// <summary>Puts this assembly's compiled Xenon Terms and Privacy pages ahead of the stock pages.</summary>
/// <remarks>
/// <para>ASP.NET Core keeps the first compiled page it finds for each page path, which is how an
/// application normally overrides a page from a Razor class library. The stock labeler host is
/// the application here, so it is not rebuilt. Instead, this hosting-startup add-on inserts our
/// application part at the front of the part list. Our pages compile to the same paths as the
/// stock pages (<c>/Areas/Xenon/Pages/Terms.cshtml</c> and <c>/Privacy.cshtml</c>), so they keep
/// the stock anonymous-access, security-header and layout conventions.</para>
/// <para>The add-on runs while the host's builder is created, before the host registers its own
/// Razor Pages and Xenon parts; those registrations reuse the same part manager and append after
/// ours.</para>
/// </remarks>
public sealed class OperatorPagesHostingStartup : IHostingStartup
{
    /// <inheritdoc/>
    public void Configure(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigureServices(services => services
            .AddMvcCore()
            .ConfigureApplicationPartManager(manager =>
            {
                System.Reflection.Assembly assembly = typeof(OperatorPagesHostingStartup).Assembly;
                ApplicationPart[] parts = [.. ApplicationPartFactory.GetApplicationPartFactory(assembly).GetApplicationParts(assembly)];

                for (int index = 0; index < parts.Length; index++)
                {
                    manager.ApplicationParts.Insert(index, parts[index]);
                }
            }));
    }
}