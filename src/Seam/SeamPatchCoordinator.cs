/// <summary>The entry modification or drain protected by a patch coordinator.</summary>
public enum SeamPatchOperation
{
    Install,
    Remove,
    Quiesce
}

/// <summary>The actual instruction range that will be modified.</summary>
public readonly record struct SeamPatchContext(nint Address, int Length, SeamPatchOperation Operation);

/// <summary>
/// Obtains exclusive access while Seam changes entry instructions. The returned scope
/// must prevent every possible caller from entering the target or its trampoline and
/// must wait for existing executions of those ranges to leave before returning.
/// </summary>
/// <remarks>
/// This interface does not itself suspend threads. Implementations must coordinate
/// native callers as well as managed callers. Returning a no-op scope is unsafe unless
/// the host has independently proved that no other thread can enter the affected code.
/// </remarks>
public interface ISeamPatchCoordinator
{
    IDisposable EnterPatch(SeamPatchContext context);
}

/// <summary>
/// Coordinates cooperating callers with an exclusive patch scope. Every call into
/// the target or its original trampoline must be enclosed in <see cref="EnterExecution"/>
/// on this same coordinator, including calls made by native threads.
/// </summary>
/// <remarks>
/// Unregistered callers are not protected or suspended. A host that cannot wrap all
/// possible calls must supply another <see cref="ISeamPatchCoordinator"/> implementation
/// with a suitable native-thread synchronization mechanism. Scopes are thread-affine
/// and must not cross an await, yield, or other thread switch. Read scopes can nest, so
/// a replacement can call the original without deadlocking.
/// </remarks>
public sealed class SeamCooperativeCoordinator : ISeamPatchCoordinator, IDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.SupportsRecursion);
    private readonly object _lifetimeGate = new();
    private readonly TimeSpan _timeout;
    private int _admittedScopes;
    private bool _disposed;

    /// <param name="timeout">
    /// The maximum wait to enter either kind of scope; defaults to 30 seconds.
    /// <see cref="Timeout.InfiniteTimeSpan"/> waits without a timeout.
    /// </param>
    public SeamCooperativeCoordinator(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout != Timeout.InfiniteTimeSpan &&
            (_timeout < TimeSpan.Zero || _timeout.TotalMilliseconds > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(timeout),
                "Use a nonnegative timeout up to Int32.MaxValue milliseconds, or Timeout.InfiniteTimeSpan.");
    }

    /// <summary>
    /// Registers the current thread as a possible target/trampoline caller until the
    /// returned scope is disposed on this same thread. May be nested on one thread.
    /// </summary>
    public IDisposable EnterExecution()
    {
        if (_lock.IsWriteLockHeld)
            throw new InvalidOperationException("Execution cannot begin inside this coordinator's patch scope.");
        return EnterScope(write: false);
    }

    /// <summary>Waits for registered executions to drain and excludes new executions.</summary>
    public IDisposable EnterPatch(SeamPatchContext context)
    {
        if (context.Address == 0)
            throw new ArgumentOutOfRangeException(nameof(context), "The patch address must be nonzero.");
        if (context.Length <= 0)
            throw new ArgumentOutOfRangeException(nameof(context), "The patch length must be positive.");
        if (!Enum.IsDefined(context.Operation))
            throw new ArgumentOutOfRangeException(nameof(context), "The patch operation is not recognized.");
        // Upgrading a caller's read scope would wait for the caller itself. Refuse
        // before entering any wait, rather than silently permitting an unsafe write.
        if (_lock.IsReadLockHeld || _lock.IsUpgradeableReadLockHeld || _lock.IsWriteLockHeld)
            throw new InvalidOperationException(
                "A patch scope cannot begin while this thread owns an execution or patch scope on the same coordinator.");
        return EnterScope(write: true);
    }

    private IDisposable EnterScope(bool write)
    {
        // Count waiting scopes as well as acquired scopes so Dispose cannot race a
        // pending lock acquisition or dispose ReaderWriterLockSlim out from under it.
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _admittedScopes++;
        }
        bool acquired = false;
        try
        {
            var scope = new Scope(this, write);
            acquired = write ? _lock.TryEnterWriteLock(_timeout) : _lock.TryEnterReadLock(_timeout);
            if (!acquired)
                throw new TimeoutException(write
                    ? "Timed out waiting for registered executions to leave the patch coordinator. No patch scope was entered."
                    : "Timed out waiting for the patch coordinator to permit execution.");
            return scope;
        }
        finally
        {
            if (!acquired)
                ScopeEnded();
        }
    }

    private void ScopeEnded()
    {
        lock (_lifetimeGate)
            _admittedScopes--;
    }

    /// <summary>
    /// Releases synchronization resources. All execution and patch scopes, including
    /// waiting callers, must have finished first. Does not dispose installed hooks.
    /// </summary>
    public void Dispose()
    {
        lock (_lifetimeGate)
        {
            if (_disposed)
                return;
            if (_admittedScopes != 0)
                throw new InvalidOperationException(
                    "The patch coordinator cannot be disposed while scopes are active or waiting. Stop its callers first.");
            _lock.Dispose();
            _disposed = true;
        }
    }

    private sealed class Scope(SeamCooperativeCoordinator owner, bool write) : IDisposable
    {
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        private bool _released;

        public void Dispose()
        {
            if (Volatile.Read(ref _released))
                return;
            if (Environment.CurrentManagedThreadId != _threadId)
                throw new InvalidOperationException(
                    "Patch coordinator scopes must be disposed on the thread that entered them; scopes cannot cross await.");
            if (write)
                owner._lock.ExitWriteLock();
            else
                owner._lock.ExitReadLock();
            Volatile.Write(ref _released, true);
            owner.ScopeEnded();
        }
    }
}
