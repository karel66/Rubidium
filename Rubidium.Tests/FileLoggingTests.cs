using Microsoft.Extensions.Configuration;
using Rubidium.Hosting;
using Rubidium.Logging;
using Rubidium.Options;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public sealed class FileLoggingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rubidium-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Relative_directory_is_resolved_against_the_base_directory()
    {
        var resolved = FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = "logs" }, @"C:\Services\Rubidium");

        Assert.Equal(@"C:\Services\Rubidium\logs", resolved);
    }

    [Fact]
    public void Absolute_directory_and_environment_variables_are_kept()
    {
        Assert.Equal(@"D:\Logs", FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = @"D:\Logs" }, @"C:\Services"));

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Assert.Equal(Path.Combine(programData, "Rubidium"),
            FileLogging.ResolveDirectory(new FileLoggingOptions { Directory = @"%ProgramData%\Rubidium" }, @"C:\Services"));
    }

    [Fact]
    public void Logger_creates_the_folder_and_writes_a_dated_file()
    {
        var options = new FileLoggingOptions { Directory = Path.Combine("nested", "logs") };

        using (var logger = FileLogging.CreateLogger(options, _root, writeToConsole: false))
            logger.Information("[{Schedule}] hello", "ping");

        var file = Assert.Single(Directory.GetFiles(Path.Combine(_root, "nested", "logs")));
        Assert.Matches(@"rubidium-\d{8}\.log$", file);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INF\] \[ping\] hello", File.ReadAllText(file));
    }

    [Fact]
    public void Without_rolling_the_file_is_plain_rubidium_log()
    {
        using (var logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, RollingInterval = Serilog.RollingInterval.Infinite }, _root, writeToConsole: false))
            logger.Information("hello");

        Assert.Equal(Path.Combine(_root, "rubidium.log"), Assert.Single(Directory.GetFiles(_root)));
    }

    [Fact]
    public void Framework_sources_never_log_below_the_configured_minimum_level()
    {
        using (var logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, MinimumLevel = Serilog.Events.LogEventLevel.Error }, _root, writeToConsole: false))
        {
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Information("Application started.");
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Error("lifetime error");
            logger.Warning("own warning");
            logger.Error("own error");
        }

        var text = File.ReadAllText(Assert.Single(Directory.GetFiles(_root)));
        Assert.DoesNotContain("Application started.", text);
        Assert.DoesNotContain("own warning", text);
        Assert.Contains("lifetime error", text);
        Assert.Contains("own error", text);
    }

    [Fact]
    public void Framework_sources_stay_quiet_at_a_low_minimum_level()
    {
        using (var logger = FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, MinimumLevel = Serilog.Events.LogEventLevel.Debug }, _root, writeToConsole: false))
        {
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "System.Net.Http.HttpClient.Rubidium.LogicalHandler").Information("Start processing HTTP request");
            logger.ForContext(Serilog.Core.Constants.SourceContextPropertyName, "Microsoft.Hosting.Lifetime").Information("Application started.");
            logger.Debug("own debug");
        }

        var text = File.ReadAllText(Assert.Single(Directory.GetFiles(_root)));
        Assert.DoesNotContain("Start processing HTTP request", text);
        Assert.Contains("Application started.", text);
        Assert.Contains("own debug", text);
    }

    [Fact]
    public void A_logging_value_that_cannot_be_read_names_the_section()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Rubidium:Logging:MinimumLevel"] = "Info", ["Rubidium:Logging:Directory"] = _root })
            .Build();
        var environment = new StubHostEnvironment("Production", _root);
        var startup = new Startup(configuration, environment, _root);

        var ex = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() => startup.ConfigureLogging(new Microsoft.Extensions.DependencyInjection.ServiceCollection()));

        Assert.StartsWith("The Rubidium:Logging settings are invalid, so no log file could be started:", ex.Message);
        Assert.Contains("MinimumLevel", ex.Message);
        Assert.False(Directory.Exists(_root) && Directory.GetFiles(_root).Length > 0);
    }

    [Fact]
    public void Settings_bind_from_the_rubidium_logging_section()
    {
        static FileLoggingOptions Bind(Dictionary<string, string?> values)
        {
            var options = new FileLoggingOptions();
            new ConfigurationBuilder().AddInMemoryCollection(values).Build()
                .GetSection(FileLoggingOptions.SectionPath)
                .Bind(options, binder => binder.ErrorOnUnknownConfiguration = true); // as Startup.ConfigureLogging does
            return options;
        }

        var defaults = Bind([]);
        Assert.Equal("logs", defaults.Directory);
        Assert.Equal(Serilog.Events.LogEventLevel.Information, defaults.MinimumLevel);
        Assert.Equal(Serilog.RollingInterval.Day, defaults.RollingInterval);

        var all = Bind(new()
        {
            ["Rubidium:Logging:Directory"] = @"C:\Logs\Rubidium",
            ["Rubidium:Logging:MinimumLevel"] = "Warning",
            ["Rubidium:Logging:RollingInterval"] = "Hour",
            ["Rubidium:Logging:RetainedFileCount"] = "7",
            ["Rubidium:Logging:FileSizeLimitMB"] = "5",
        });
        Assert.Equal(@"C:\Logs\Rubidium", all.Directory);
        Assert.Equal(Serilog.Events.LogEventLevel.Warning, all.MinimumLevel);
        Assert.Equal(Serilog.RollingInterval.Hour, all.RollingInterval);
        Assert.Equal(7, all.RetainedFileCount);
        Assert.Equal(5, all.FileSizeLimitMB);
    }

    [Fact]
    public void Invalid_settings_throw()
    {
        var ex = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            FileLogging.CreateLogger(new FileLoggingOptions { Directory = _root, RetainedFileCount = 0 }, _root, writeToConsole: false));

        Assert.Contains("RetainedFileCount", ex.Message);
    }

    [Fact]
    public void Several_invalid_settings_are_reported_in_one_sentence_list()
    {
        var ex = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            FileLogging.CreateLogger(new FileLoggingOptions { Directory = " ", RetainedFileCount = 0 }, _root, writeToConsole: false));

        Assert.Equal("Rubidium:Logging:Directory is required. Rubidium:Logging:RetainedFileCount must be at least 1.", ex.Message);
    }

    [Fact]
    public void Unwritable_folder_throws_a_clear_error()
    {
        // A file where the folder should be makes the folder impossible to create.
        Directory.CreateDirectory(_root);
        var blocker = Path.Combine(_root, "blocked");
        File.WriteAllText(blocker, "");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            FileLogging.CreateLogger(new FileLoggingOptions { Directory = blocker }, _root, writeToConsole: false));

        Assert.Contains("can't be written", ex.Message);
    }
}
