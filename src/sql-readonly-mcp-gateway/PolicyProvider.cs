using Microsoft.Data.Sqlite;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SqlReadonlyMcpGateway;

/// <summary>
/// Loads <see cref="SqlPolicy"/> from YAML and hot-reloads it when the file changes.
/// A broken edit never replaces a working policy: the previous one stays active.
/// </summary>
public sealed class PolicyProvider : IDisposable
{
    private readonly string _path;
    private readonly FileSystemWatcher? _watcher;
    private readonly Lock _gate = new();
    private SqlPolicy _current;
    private Timer? _debounce;
    private int _version;
    private string? _lastError;
    private bool _disposed;

    public PolicyProvider(string path, bool watch = true)
    {
        _path = Path.GetFullPath(path);
        _current = LoadFile(_path);
        if (watch)
        {
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(_path)!, Path.GetFileName(_path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            _watcher.Changed += (_, _) => ScheduleReload();
            _watcher.Created += (_, _) => ScheduleReload();
            _watcher.Renamed += (_, _) => ScheduleReload();
            _watcher.Error += (_, _) => ScheduleReload();
            _watcher.EnableRaisingEvents = true;
        }
    }

    public SqlPolicy Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>Incremented on each successful reload; lets caches detect a new policy.</summary>
    public int Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>Message of the last rejected reload; null after a successful reload.</summary>
    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                return _lastError;
            }
        }
    }

    public event EventHandler<SqlPolicy>? Reloaded;

    /// <summary>Raised with the error message after a reload is rejected. Subscriber exceptions are ignored.</summary>
    public event EventHandler<string>? ReloadFailed;

    /// <summary>Re-reads the file. Returns false (and keeps the old policy) when the new content is invalid, unreadable, or the provider is disposed.</summary>
    public bool Reload()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
        }

        SqlPolicy next;
        try
        {
            next = LoadFile(_path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var message = ex.Message;
            lock (_gate)
            {
                _lastError = message;
            }

            Raise(ReloadFailed, message);
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            _current = next;
            _version++;
            _lastError = null;
        }

        Raise(Reloaded, next);
        return true;
    }

    // Each subscriber runs in isolation so that one throwing handler cannot stop the others.
    private void Raise<T>(EventHandler<T>? handler, T args)
    {
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<T>)subscriber)(this, args);
            }
            catch (Exception)
            {
                // A faulty subscriber must not prevent the swap or the remaining subscribers.
            }
        }
    }

    public static SqlPolicy Parse(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithDuplicateKeyChecking()
            .Build();
        var policy = deserializer.Deserialize<SqlPolicy?>(yaml) ?? new SqlPolicy();
        policy.Validate();
        return policy;
    }

    /// <summary>
    /// Parses the policy file at <paramref name="path"/>. A relative <c>audit.path</c> and a relative SQLite
    /// <c>Data Source</c> in the inline <c>connectionString</c> are resolved against the folder that contains the
    /// file, not the process working directory. A connection string taken from <c>connectionStringEnv</c> is not rewritten.
    /// </summary>
    public static SqlPolicy LoadFile(string path)
    {
        var policy = Parse(File.ReadAllText(path));
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(path))!;

        if (policy.Audit.Kind != AuditKind.None && !Path.IsPathRooted(policy.Audit.Path))
        {
            policy.Audit.Path = Path.GetFullPath(policy.Audit.Path, baseDir);
        }

        if (policy.Dialect == SqlDialect.Sqlite && !string.IsNullOrWhiteSpace(policy.ConnectionString))
        {
            policy.ConnectionString = ResolveSqliteDataSource(policy.ConnectionString, baseDir);
        }

        return policy;
    }

    // Leaves the string unchanged when it cannot be parsed, when there is no file-backed data source, or when the source is already absolute.
    private static string ResolveSqliteDataSource(string connectionString, string baseDir)
    {
        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            return connectionString;
        }

        var source = builder.DataSource;
        if (string.IsNullOrEmpty(source)
            || string.Equals(source, ":memory:", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || Path.IsPathRooted(source))
        {
            return connectionString;
        }

        builder.DataSource = Path.GetFullPath(source, baseDir);
        return builder.ToString();
    }

    private void ScheduleReload()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _debounce?.Dispose();
            _debounce = new Timer(_ => ReloadFromTimer(), null, 100, Timeout.Infinite);
        }
    }

    // Runs on a thread-pool thread, where an unhandled exception would terminate the host process.
    private void ReloadFromTimer()
    {
        try
        {
            Reload();
        }
        catch (Exception)
        {
            // Reload reports its failures through LastError and ReloadFailed; nothing may escape here.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _debounce?.Dispose();
        }

        _watcher?.Dispose();
    }
}
