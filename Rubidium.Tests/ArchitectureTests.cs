using NetArchTest.Rules;

namespace Rubidium.Tests;

/// <summary>
/// Keeps Rubidium's folders loosely coupled: each module (namespace) may use only the modules listed for it, so
/// dependencies run one way and never in a cycle. Only Program and Startup (the composition root) use them all.
/// </summary>
public class ArchitectureTests
{
    private static readonly string[] Modules = ["Authentication", "Hosting", "Logging", "Http", "Scheduling", "Options"];

    private static Types RubidiumTypes => Types.InAssembly(typeof(Program).Assembly);

    [Theory]
    [InlineData("Authentication", new string[] { })]
    [InlineData("Hosting", new string[] { }, Skip = "Task 2")]
    [InlineData("Logging", new[] { "Hosting" }, Skip = "Task 2")]
    [InlineData("Http", new[] { "Authentication" }, Skip = "Task 3")]
    [InlineData("Scheduling", new[] { "Http", "Hosting" }, Skip = "Task 4")]
    [InlineData("Options", new[] { "Scheduling", "Http", "Authentication", "Logging" })]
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
}
