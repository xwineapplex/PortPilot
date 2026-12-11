using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PortPilot_Project.Config;

/// <summary>
/// Load and atomically persist application configuration as JSON.
/// </summary>
/// <remarks>
/// Serialize in-process saves per store instance with a semaphore and coordinate cross-instance
/// or cross-process saves through a companion lock file.
/// </remarks>
public sealed class ConfigStore
{
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(20);

    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // Protect only this ConfigStore instance; cross-instance saves use the companion .lock file.
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly Action<string, string> _replaceFile;
    private readonly Action<string>? _beforeReplace;
    private readonly TimeSpan _lockTimeout;

    /// <summary>
    /// Return the target path of the configuration JSON file.
    /// </summary>
    public string ConfigPath { get; }

    /// <summary>
    /// Initialize a configuration store targeting the specified path or the default user path.
    /// </summary>
    /// <param name="configPath">Provide an optional custom configuration file path.</param>
    public ConfigStore(string? configPath = null)
        : this(configPath, ReplaceDestinationFile, beforeReplace: null, DefaultLockTimeout)
    {
    }

    internal ConfigStore(
        string? configPath,
        Action<string, string>? replaceFile,
        Action<string>? beforeReplace = null,
        TimeSpan? lockTimeout = null)
    {
        ConfigPath = configPath ?? GetDefaultConfigPath();
        _replaceFile = replaceFile ?? ReplaceDestinationFile;
        _beforeReplace = beforeReplace;
        _lockTimeout = lockTimeout ?? DefaultLockTimeout;
    }

    /// <summary>
    /// Load configuration synchronously from disk, or return defaults when the file is absent.
    /// </summary>
    /// <returns>Return the deserialized configuration or a default instance.</returns>
    public AppConfig Load()
    {
        if (!File.Exists(ConfigPath))
            return new AppConfig();

        try
        {
            using var stream = OpenReadStream(ConfigPath);
            var config = JsonSerializer.Deserialize<AppConfig>(stream, _jsonOptions);
            return config ?? new AppConfig();
        }
        catch (FileNotFoundException)
        {
            return new AppConfig();
        }
    }

    /// <summary>
    /// Load configuration asynchronously from disk, or return defaults when the file is absent.
    /// </summary>
    /// <param name="cancellationToken">Observe cancellation while reading and deserializing.</param>
    /// <returns>Return the deserialized configuration or a default instance.</returns>
    public async Task<AppConfig> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(ConfigPath))
            return new AppConfig();

        try
        {
            await using var stream = OpenReadStream(ConfigPath);
            var config = await JsonSerializer
                .DeserializeAsync<AppConfig>(stream, _jsonOptions, cancellationToken)
                .ConfigureAwait(false);
            return config ?? new AppConfig();
        }
        catch (FileNotFoundException)
        {
            return new AppConfig();
        }
    }

    /// <summary>
    /// Atomically persist an immutable snapshot of the given configuration to disk.
    /// </summary>
    /// <param name="config">Provide the configuration state to snapshot and serialize.</param>
    /// <param name="cancellationToken">Observe cancellation before replacing the destination.</param>
    public async Task SaveAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        // Capture an immutable snapshot immediately so later caller mutations cannot affect saving.
        var snapshot = AppConfigSnapshot.From(config);

        await _saveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var fullConfigPath = Path.GetFullPath(ConfigPath);
            var dir = Path.GetDirectoryName(fullConfigPath);
            if (string.IsNullOrWhiteSpace(dir))
                throw new IOException("Configuration directory path could not be resolved.");

            Directory.CreateDirectory(dir);

            var lockPath = fullConfigPath + ".lock";
            await using var interprocessLock = await AcquireInterprocessLockAsync(lockPath, cancellationToken)
                .ConfigureAwait(false);

            var fileName = Path.GetFileName(fullConfigPath);
            var tempPath = Path.Combine(dir, $".{fileName}.{Guid.NewGuid():N}.tmp");
            var replaced = false;

            try
            {
                await using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    await JsonSerializer
                        .SerializeAsync(stream, snapshot, _jsonOptions, cancellationToken)
                        .ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                _beforeReplace?.Invoke(tempPath);
                cancellationToken.ThrowIfCancellationRequested();

                _replaceFile(tempPath, fullConfigPath);
                replaced = true;
            }
            finally
            {
                if (!replaced)
                    TryDeleteFile(tempPath);
            }
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private async Task<FileStream> AcquireInterprocessLockAsync(
        string lockPath,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException ex) when (
                ex is not DirectoryNotFoundException
                and not PathTooLongException
                and not DriveNotFoundException
                && !Directory.Exists(lockPath)
                && stopwatch.Elapsed < _lockTimeout)
            {
                await Task.Delay(LockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static FileStream OpenReadStream(string path)
        => new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

    private static void ReplaceDestinationFile(string sourcePath, string destinationPath)
        => File.Move(sourcePath, destinationPath, overwrite: true);

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors so the original save failure or cancellation is preserved.
        }
    }

    private static string GetDefaultConfigPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(baseDir, "PortPilot", "config.json");
    }

    private sealed record AppConfigSnapshot(
        IReadOnlyList<UsbTriggerRuleSnapshot> Rules,
        string Language,
        string? LastSelectedMonitorId,
        ushort? LastInputSource,
        bool MinimizeToTrayOnClose,
        bool MonitoringEnabled)
    {
        public static AppConfigSnapshot From(AppConfig source)
        {
            var rules = source.Rules is { Count: > 0 }
                ? source.Rules
                    .Where(static r => r is not null)
                    .Select(UsbTriggerRuleSnapshot.From)
                    .ToArray()
                : Array.Empty<UsbTriggerRuleSnapshot>();

            return new AppConfigSnapshot(
                rules,
                source.Language ?? "auto",
                source.LastSelectedMonitorId,
                source.LastInputSource,
                source.MinimizeToTrayOnClose,
                source.MonitoringEnabled);
        }
    }

    private sealed record UsbTriggerRuleSnapshot(
        string? Vid,
        string? Pid,
        UsbEventActionSnapshot? OnAdded,
        UsbEventActionSnapshot? OnRemoved,
        UsbTriggerActionSnapshot? Action)
    {
        public static UsbTriggerRuleSnapshot From(UsbTriggerRule rule)
            => new(
                rule.Vid,
                rule.Pid,
                rule.OnAdded is null ? null : UsbEventActionSnapshot.From(rule.OnAdded),
                rule.OnRemoved is null ? null : UsbEventActionSnapshot.From(rule.OnRemoved),
                rule.Action is null ? null : UsbTriggerActionSnapshot.From(rule.Action));
    }

    private sealed record UsbEventActionSnapshot(
        string? MonitorId,
        ushort InputSource)
    {
        public static UsbEventActionSnapshot From(UsbEventAction action)
            => new(action.MonitorId, action.InputSource);
    }

    private sealed record UsbTriggerActionSnapshot(
        string? MonitorId,
        ushort InputSource,
        bool TriggerOnAdded,
        bool TriggerOnRemoved)
    {
        public static UsbTriggerActionSnapshot From(UsbTriggerAction action)
            => new(
                action.MonitorId,
                action.InputSource,
                action.TriggerOnAdded,
                action.TriggerOnRemoved);
    }
}
