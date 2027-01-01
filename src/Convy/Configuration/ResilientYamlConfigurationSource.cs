using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Extensions.Configuration;
using NetEscapades.Configuration.Yaml;
using Serilog;

namespace Convy.Configuration;

/// <summary>
/// YAML configuration file that survives broken edits and reloads reliably on Docker bind mounts
/// via polling: when a reload fails to parse, the previous configuration stays in effect (and the
/// error is logged once per unchanged broken file state) instead of the file's settings
/// disappearing. A broken file at startup still fails fast.
/// </summary>
public sealed class ResilientYamlConfigurationSource : YamlConfigurationSource
{
    /// <summary>
    /// When <c>true</c> (the default) and <see cref="FileConfigurationSource.ReloadOnChange"/> is enabled,
    /// polls file metadata instead of relying on OS inotify watchers (which miss edits on Docker bind mounts).
    /// </summary>
    public bool UsePolling { get; set; } = true;

    /// <summary>How often to check the file for modifications when polling is enabled.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public override IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        EnsureDefaults(builder);
        return new ResilientYamlConfigurationProvider(this);
    }
}

/// <inheritdoc cref="ResilientYamlConfigurationSource"/>
public sealed class ResilientYamlConfigurationProvider : YamlConfigurationProvider
{
    private readonly object _sync = new();
    private readonly bool _usePolling;
    private readonly TimeSpan _pollInterval;

    private Timer? _pollTimer;
    private FileState _lastState;
    private bool _initialized;
    private bool _disposed;

    public ResilientYamlConfigurationProvider(ResilientYamlConfigurationSource source)
        : base(SuppressBaseWatcher(source, out var usePolling))
    {
        if (usePolling)
        {
            source.ReloadOnChange = true;
        }

        _usePolling = usePolling;
        _pollInterval = source.PollInterval;
    }

    public override void Load()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _lastState = CaptureFileState();
            base.Load();
            _initialized = true;
            EnsurePollingStarted();
        }
    }

    public override void Load(Stream stream)
    {
        try
        {
            // The base parser only replaces Data after a successful parse.
            base.Load(stream);
        }
        catch (Exception ex) when (_initialized)
        {
            Log.Error(ex, "Could not parse '{Path}'; the previous configuration stays in effect.", Source.Path);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_sync)
            {
                _disposed = true;
                _pollTimer?.Dispose();
                _pollTimer = null;
            }
        }

        base.Dispose(disposing);
    }

    private static ResilientYamlConfigurationSource SuppressBaseWatcher(
        ResilientYamlConfigurationSource source, out bool usePolling)
    {
        ArgumentNullException.ThrowIfNull(source);

        usePolling = source.ReloadOnChange && source.UsePolling;
        if (usePolling)
        {
            if (source.PollInterval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(source), "PollInterval must be greater than zero.");
            }

            // Prevent FileConfigurationProvider's base constructor from registering an OS
            // FileSystemWatcher via FileProvider.Watch when polling handles reloads.
            source.ReloadOnChange = false;
        }

        return source;
    }

    private void EnsurePollingStarted()
    {
        if (!_usePolling || _disposed || _pollTimer is not null)
        {
            return;
        }

        _pollTimer = new Timer(
            static state => ((ResilientYamlConfigurationProvider)state!).Poll(),
            this,
            _pollInterval,
            Timeout.InfiniteTimeSpan);
    }

    private void Poll()
    {
        var shouldFireReload = false;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var currentState = CaptureFileState();
                if (currentState != _lastState)
                {
                    shouldFireReload = TryApplyChange(currentState);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unexpected error while polling '{Path}'; the previous configuration stays in effect.", Source.Path);
            }
            finally
            {
                if (!_disposed)
                {
                    try
                    {
                        _pollTimer?.Change(_pollInterval, Timeout.InfiniteTimeSpan);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        if (shouldFireReload)
        {
            OnReload();
        }
    }

    private bool TryApplyChange(FileState currentState)
    {
        if (!currentState.Exists)
        {
            _lastState = currentState;
            if (Source.Optional)
            {
                Data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                return true;
            }

            Log.Error("Configuration file '{Path}' is missing; the previous configuration stays in effect.", Source.Path);
            return false;
        }

        var file = Source.FileProvider?.GetFileInfo(Source.Path ?? string.Empty);
        if (file is null || !file.Exists || file.IsDirectory)
        {
            return false;
        }

        Stream stream;
        try
        {
            stream = file.CreateReadStream();
        }
        catch (IOException)
        {
            // Transient sharing violation while an editor is saving; retry on the next tick.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        using (stream)
        {
            // Record the observed file state before parsing so an unchanged broken file
            // is not re-parsed or logged again on subsequent ticks.
            _lastState = currentState;

            try
            {
                base.Load(stream);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not parse '{Path}'; the previous configuration stays in effect.", Source.Path);
                return false;
            }
        }
    }

    private FileState CaptureFileState()
    {
        var path = Source.Path;
        if (string.IsNullOrEmpty(path) || Source.FileProvider is null)
        {
            return FileState.Missing;
        }

        var file = Source.FileProvider.GetFileInfo(path);
        if (file is null || !file.Exists || file.IsDirectory)
        {
            return FileState.Missing;
        }

        try
        {
            return new FileState(true, file.LastModified.ToUniversalTime(), file.Length);
        }
        catch (FileNotFoundException)
        {
            return FileState.Missing;
        }
        catch (IOException)
        {
            return _lastState;
        }
    }

    private readonly record struct FileState(bool Exists, DateTimeOffset LastWriteTimeUtc, long Length)
    {
        public static FileState Missing => new(false, DateTimeOffset.MinValue, -1);
    }
}
