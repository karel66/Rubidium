using System.Runtime.CompilerServices;
using NetArchTest.Rules;

namespace Rubidium.Tests;

/// <summary>
/// Keeps Rubidium's folders loosely coupled: every type belongs to a known module (or is Program/Startup), each module
/// may use only the modules listed for it, and third-party logging or internal framework details stay contained.
/// </summary>
public class ArchitectureTests
{
    private static readonly string[] Modules = ["Authentication", "Hosting", "Logging", "Http", "Scheduling", "Options"];

    private static Types RubidiumTypes => Types.InAssembly(typeof(Program).Assembly);

    [Theory]
    [InlineData("Authentication", new string[] { })]
    [InlineData("Hosting", new string[] { })]
    [InlineData("Logging", new[] { "Hosting" })]
    [InlineData("Http", new[] { "Authentication" })]
    [InlineData("Scheduling", new[] { "Http", "Hosting" })]
    [InlineData("Options", new[] { "Scheduling", "Http", "Authentication", "Logging", "Hosting" })]
    public void Module_depends_only_on_its_allowed_modules(string module, string[] allowed)
    {
        var forbidden = Modules.Where(m => m != module && !allowed.Contains(m)).Select(m => $"Rubidium.{m}").ToArray();

        var result = RubidiumTypes.That().ResideInNamespace($"Rubidium.{module}")
            .ShouldNot().HaveDependencyOnAny(forbidden).GetResult();

        Assert.True(result.IsSuccessful,
            $"Rubidium.{module} may only use {string.Join(", ", allowed.DefaultIfEmpty("no other module"))}; these types break that: "
            + string.Join(", ", result.FailingTypes?.Select(t => t.FullName) ?? []));
    }

    [Fact]
    public void No_module_depends_on_the_composition_root()
    {
        var failing = Modules
            .Select(m => RubidiumTypes.That().ResideInNamespace($"Rubidium.{m}")
                .ShouldNot().HaveDependencyOnAny("Rubidium.Program", "Rubidium.Startup").GetResult())
            .SelectMany(r => r.FailingTypes?.Select(t => t.FullName) ?? []);

        Assert.Empty(failing);
    }

    [Fact]
    public void Every_type_lives_in_a_known_module_or_the_composition_root()
    {
        var allowedNamespaces = Modules.Select(m => $"Rubidium.{m}").ToHashSet(StringComparer.Ordinal);
        var stray = typeof(Program).Assembly.GetTypes()
            .Where(t => t.DeclaringType is null && !t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            .Where(t => t != typeof(Program) && t != typeof(Startup) && (t.Namespace is null || !allowedNamespaces.Contains(t.Namespace)))
            .Select(t => t.FullName)
            .ToList();

        Assert.Empty(stray);
    }

    [Fact]
    public void Only_Logging_and_Startup_depend_on_Serilog()
    {
        var nonLoggingModules = Modules.Where(m => m != "Logging")
            .Select(m => RubidiumTypes.That().ResideInNamespace($"Rubidium.{m}")
                .ShouldNot().HaveDependencyOnAny("Serilog").GetResult())
            .SelectMany(r => r.FailingTypes?.Select(t => t.FullName) ?? []);
        var programCheck = RubidiumTypes.That().HaveName("Program")
            .ShouldNot().HaveDependencyOnAny("Serilog").GetResult()
            .FailingTypes?.Select(t => t.FullName) ?? [];

        Assert.Empty(nonLoggingModules.Concat(programCheck));
    }

    [Fact]
    public void Tests_do_not_depend_on_internal_hosting_types()
    {
        var result = Types.InAssembly(typeof(ArchitectureTests).Assembly)
            .ShouldNot().HaveDependencyOnAny("Microsoft.Extensions.Hosting.Internal").GetResult();

        Assert.True(result.IsSuccessful,
            "Tests must not depend on Microsoft.Extensions.Hosting.Internal: "
            + string.Join(", ", result.FailingTypes?.Select(t => t.FullName) ?? []));
    }
}
