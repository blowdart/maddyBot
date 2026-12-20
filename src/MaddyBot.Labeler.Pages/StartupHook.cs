// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;

/// <summary>Lets the stock host resolve this add-on by name without editing its dependency manifest.</summary>
/// <remarks>
/// <para>.NET runs a startup hook from the full path in <c>DOTNET_STARTUP_HOOKS</c> before the host's
/// <c>Main</c>. The host's dependency manifest does not list this assembly, so ASP.NET Core could not
/// load it by name for <c>ASPNETCORE_HOSTINGSTARTUPASSEMBLIES</c>. The hook returns the already-loaded
/// assembly when the runtime asks for it.</para>
/// <para>The runtime requires this exact type name, outside any namespace.</para>
/// </remarks>
[SuppressMessage("Design", "CA1050:Declare types in namespaces", Justification = "The .NET startup hook contract requires a type named StartupHook in the global namespace.")]
internal static class StartupHook
{
    /// <summary>Registers name resolution for this assembly in the default load context.</summary>
    public static void Initialize()
    {
        Assembly self = typeof(StartupHook).Assembly;
        string name = self.GetName().Name!;

        AssemblyLoadContext.Default.Resolving += (_, requested) =>
            string.Equals(requested.Name, name, StringComparison.Ordinal) ? self : null;
    }
}