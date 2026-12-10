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
    public int Version { get; private set; }

    public string? LastError { get; private set; }

    public event EventHandler<SqlPolicy>? Reloaded;

    /// <summary>Re-reads the file. Returns false (and keeps the old policy) when the new content is invalid.</summary>
    public bool Reload()
    {
        SqlPolicy next;
        try
        {
            next = LoadFile(_path);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or YamlDotNet.Core.YamlException)
        {
            LastError = ex.Message;
            return false;
        }

        lock (_gate)
        {
            _current = next;
            Version++;
            LastError = null;
        }

        Reloaded?.Invoke(this, next);
        return true;
    }

    public static SqlPolicy Parse(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .Build();
        var policy = deserializer.Deserialize<SqlPolicy?>(yaml) ?? new SqlPolicy();
        policy.Validate();
        return policy;
    }

    public static SqlPolicy LoadFile(string path) => Parse(File.ReadAllText(path));

    private void ScheduleReload()
    {
        lock (_gate)
        {
            _debounce?.Dispose();
            _debounce = new Timer(_ => Reload(), null, 100, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        lock (_gate)
        {
            _debounce?.Dispose();
        }
    }
}
