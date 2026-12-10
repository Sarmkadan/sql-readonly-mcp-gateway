using System.Data.Common;

namespace SqlReadonlyMcpGateway;

/// <summary>
/// Audit sink that follows the policy's <c>audit</c> section: when <see cref="AuditOptions.Kind"/> or
/// <see cref="AuditOptions.Path"/> change on reload, new entries go to a freshly opened sink.
/// The old sink is disposed only after writes already in flight on it have completed.
/// </summary>
/// <remarks>
/// If the new sink cannot be opened, the failure is written to stderr and every later write throws
/// <see cref="InvalidOperationException"/> until a reload succeeds; callers are expected to handle that.
/// </remarks>
public sealed class ReloadingAuditSink : IAuditSink, IDisposable
{
    private readonly PolicyProvider _policies;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IAuditSink? _inner;
    private string? _failure;
    private AuditKind _kind;
    private string _path;

    public ReloadingAuditSink(PolicyProvider policies)
    {
        _policies = policies;
        var options = policies.Current.Audit;
        _kind = options.Kind;
        _path = options.Path;
        (_inner, _failure) = Open(options);
        _policies.Reloaded += OnReloaded;
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        // Holding the gate for the whole write means a swap can never dispose a sink mid-write.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_inner is null)
            {
                throw new InvalidOperationException($"audit sink unavailable: {_failure}");
            }

            await _inner.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _policies.Reloaded -= OnReloaded;
        _gate.Wait();
        IAuditSink? inner;
        try
        {
            inner = _inner;
            _inner = null;
        }
        finally
        {
            _gate.Release();
        }

        (inner as IDisposable)?.Dispose();
        _gate.Dispose();
    }

    private void OnReloaded(object? sender, SqlPolicy policy)
    {
        var options = policy.Audit;
        IAuditSink? previous;
        _gate.Wait();
        try
        {
            if (options.Kind == _kind && string.Equals(options.Path, _path, StringComparison.Ordinal))
            {
                return;
            }

            (var next, _failure) = Open(options);
            previous = _inner;
            _inner = next;
            _kind = options.Kind;
            _path = options.Path;
        }
        finally
        {
            _gate.Release();
        }

        (previous as IDisposable)?.Dispose();
    }

    private static (IAuditSink? Sink, string? Failure) Open(AuditOptions options)
    {
        try
        {
            return (SqliteAuditSink.Create(options), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or DbException)
        {
            var failure = $"{ex.GetType().Name}: {ex.Message}";
            Console.Error.WriteLine($"sql-readonly-mcp-gateway: could not open {options.Kind} audit sink: {failure}");
            return (null, failure);
        }
    }
}
