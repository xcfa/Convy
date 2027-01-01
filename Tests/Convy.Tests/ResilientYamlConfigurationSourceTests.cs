using System.Collections.Concurrent;
using Convy.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Convy.Tests;

public sealed class ResilientYamlConfigurationSourceTests : IDisposable
{
    private readonly string _tempDir;

    public ResilientYamlConfigurationSourceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"convy-yaml-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task ReloadsModifiedFileViaPolling()
    {
        var fileName = "configuration.yml";
        var fullPath = Path.Combine(_tempDir, fileName);
        await File.WriteAllTextAsync(fullPath, "search:\n  batch_size: 3\n");

        using var fileProvider = new PhysicalFileProvider(_tempDir);
        using var config = BuildConfig(fileProvider, fileName);

        Assert.Equal("3", config["search:batch_size"]);

        var reloaded = WaitForReload(config);
        await WriteWithFreshTimestampAsync(fullPath, "search:\n  batch_size: 12\n");

        await reloaded.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("12", config["search:batch_size"]);
    }

    [Fact]
    public async Task PreservesPreviousConfigLogsOncePerBrokenStateAndRecovers()
    {
        var fileName = $"broken-{Guid.NewGuid():N}.yml";
        var fullPath = Path.Combine(_tempDir, fileName);
        await File.WriteAllTextAsync(fullPath, "retention:\n  jobsRetentionDays: 30\n");

        var sink = new RecordingSink();
        var previousLogger = Log.Logger;
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();

        try
        {
            using var fileProvider = new PhysicalFileProvider(_tempDir);
            using var config = BuildConfig(fileProvider, fileName);

            Assert.Equal("30", config["retention:jobsRetentionDays"]);

            // Introduce invalid YAML; previous value stays active and the error is logged once.
            await WriteWithFreshTimestampAsync(fullPath, "retention:\n  jobsRetentionDays: [unclosed\n");

            await WaitUntilAsync(() => sink.CountParseErrors(fileName) >= 1, TimeSpan.FromSeconds(5));
            // Let multiple poll ticks pass without modifying the broken file.
            await Task.Delay(200);

            Assert.Equal(1, sink.CountParseErrors(fileName));
            Assert.Equal("30", config["retention:jobsRetentionDays"]);

            // Recovery: saving valid YAML reloads the configuration.
            var reloaded = WaitForReload(config);
            await WriteWithFreshTimestampAsync(fullPath, "retention:\n  jobsRetentionDays: 45\n");

            await reloaded.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("45", config["retention:jobsRetentionDays"]);
            Assert.Equal(1, sink.CountParseErrors(fileName));
        }
        finally
        {
            Log.Logger = previousLogger;
        }
    }

    [Fact]
    public async Task DetectsFileCreatedAfterStartupAndHandlesBrokenInitialCreation()
    {
        var fileName = $"late-{Guid.NewGuid():N}.yml";
        var fullPath = Path.Combine(_tempDir, fileName);

        var sink = new RecordingSink();
        var previousLogger = Log.Logger;
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();

        try
        {
            using var fileProvider = new PhysicalFileProvider(_tempDir);
            using var config = BuildConfig(fileProvider, fileName, optional: true);

            Assert.Null(config["retention:jobsRetentionDays"]);

            // Create the previously-missing file with broken YAML; must not throw and logs once.
            await WriteWithFreshTimestampAsync(fullPath, "retention: [broken\n");

            await WaitUntilAsync(() => sink.CountParseErrors(fileName) >= 1, TimeSpan.FromSeconds(5));
            await Task.Delay(200);

            Assert.Equal(1, sink.CountParseErrors(fileName));
            Assert.Null(config["retention:jobsRetentionDays"]);

            // Replace with valid YAML; polling picks it up.
            var reloaded = WaitForReload(config);
            await WriteWithFreshTimestampAsync(fullPath, "retention:\n  jobsRetentionDays: 14\n");

            await reloaded.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("14", config["retention:jobsRetentionDays"]);
        }
        finally
        {
            Log.Logger = previousLogger;
        }
    }

    [Fact]
    public async Task BrokenFileAtStartupFailsFast()
    {
        var fileName = "broken-startup.yml";
        var fullPath = Path.Combine(_tempDir, fileName);
        await File.WriteAllTextAsync(fullPath, "retention: [unclosed\n");

        using var fileProvider = new PhysicalFileProvider(_tempDir);
        Assert.ThrowsAny<Exception>(() => BuildConfig(fileProvider, fileName));
    }

    private static ConfigurationRoot BuildConfig(IFileProvider fileProvider, string path, bool optional = true)
    {
        var builder = new ConfigurationBuilder();
        builder.Add<ResilientYamlConfigurationSource>(source =>
        {
            source.FileProvider = fileProvider;
            source.Path = path;
            source.Optional = optional;
            source.ReloadOnChange = true;
            source.UsePolling = true;
            source.PollInterval = TimeSpan.FromMilliseconds(30);
        });

        return (ConfigurationRoot)builder.Build();
    }

    private static Task WaitForReload(IConfigurationRoot config)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = config.GetReloadToken();
        token.RegisterChangeCallback(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
        return tcs.Task;
    }

    private static async Task WriteWithFreshTimestampAsync(string path, string content)
    {
        var previousWrite = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        await File.WriteAllTextAsync(path, content);
        var now = DateTime.UtcNow;
        var nextWrite = now > previousWrite ? now : previousWrite.AddSeconds(1);
        File.SetLastWriteTimeUtc(path, nextWrite);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not met within the allotted timeout.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class RecordingSink : ILogEventSink
    {
        private readonly ConcurrentQueue<LogEvent> _events = new();

        public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

        public int CountParseErrors(string path) =>
            _events.Count(e =>
                e.Level == LogEventLevel.Error
                && e.MessageTemplate.Text.Contains("Could not parse", StringComparison.Ordinal)
                && e.Properties.TryGetValue("Path", out var prop)
                && prop is ScalarValue { Value: string s }
                && string.Equals(s, path, StringComparison.Ordinal));
    }
}
