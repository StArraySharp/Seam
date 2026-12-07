using System.Reflection;
using System.Runtime.InteropServices;
using SeamCore;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

/// <summary>
/// A process-retained entry detour. Dispose disables the replacement but retains the
/// relay and trampoline. Release restores the original entry and frees both mappings.
/// </summary>
public sealed class SeamHook : IDisposable
{
    private readonly byte[] _original, _patch;
    private readonly Delegate _replacement;
    private readonly NativeMemory _memory;
    private readonly ManagedBridge? _bridge;
    private readonly MethodInfo? _targetMethod;
    private readonly nint _replacementAddress;
    private ISeamPatchCoordinator? _coordinator;
    private bool _installed, _enabled, _released, _enableInProgress, _quiesceInProgress, _releaseInProgress, _restoreAttempted, _faulted;
    private IDisposable? _quiesceScope;

    internal SeamHook(nint target, nint patchAddress, nint trampoline, nint relay, nint routeSlot,
        nint replacementAddress, byte[] original, byte[] patch, Delegate replacement,
        Delegate? originalDelegate, NativeMemory memory, ManagedBridge? bridge, MethodInfo? targetMethod,
        RuntimeEnvironment environment, ISeamPatchCoordinator? coordinator)
    {
        TargetAddress = target; PatchAddress = patchAddress; OriginalAddress = trampoline;
        RelayAddress = relay; RouteSlotAddress = routeSlot; _replacementAddress = replacementAddress;
        _original = original; _patch = patch; _replacement = replacement;
        OriginalDelegate = originalDelegate; _memory = memory; _bridge = bridge;
        _targetMethod = targetMethod; _coordinator = coordinator;
        Platform = environment.PublicPlatform; Architecture = environment.PublicArchitecture;
    }

    public nint TargetAddress { get; }
    public nint PatchAddress { get; }
    public nint OriginalAddress { get; }
    public nint RelayAddress { get; }
    public nint RouteSlotAddress { get; }
    public Delegate? OriginalDelegate { get; }
    public SeamPlatform Platform { get; }
    public SeamArchitecture Architecture { get; }
    public int OverwriteLength => _original.Length;
    public bool IsPrepared { get { lock (Seam.Gate) return !_released; } }
    public bool IsInstalled { get { lock (Seam.Gate) return _installed; } }
    public bool IsEnabled { get { lock (Seam.Gate) return _enabled; } }
    public bool IsReleased { get { lock (Seam.Gate) return _released; } }

    public TDelegate GetOriginal<TDelegate>() where TDelegate : Delegate
    {
        lock (Seam.Gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            return OriginalDelegate is null ? Marshal.GetDelegateForFunctionPointer<TDelegate>(OriginalAddress)
                : OriginalDelegate as TDelegate ?? throw new ArgumentException("Use the delegate type supplied for the managed hook.");
        }
    }

    public void Enable(ISeamPatchCoordinator? coordinator = null)
    {
        lock (Seam.Gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            if (_faulted) throw new InvalidOperationException("The hook is faulted after an unsuccessful entry write or rollback; do not release its resources.");
            if (_quiesceScope is not null || _quiesceInProgress || _releaseInProgress)
                throw new InvalidOperationException("Cannot enable a hook while it is quiescing or releasing.");
            if (_installed)
            {
                BindCoordinator(coordinator);
                if (_enabled) return;
                _memory.ExchangePointer(RouteSlotAddress, _replacementAddress);
                _enabled = true;
                return;
            }
            if (_enabled)
                throw new InvalidOperationException("A released route cannot be enabled.");
            if (_enableInProgress) throw new InvalidOperationException("An entry installation is already in progress.");
            _enableInProgress = true;
        }

        IDisposable? patchScope = null;
        try
        {
            var selected = BindCoordinatorForOperation(coordinator);
            patchScope = selected.EnterPatch(new SeamPatchContext(PatchAddress, OverwriteLength, SeamPatchOperation.Install));
            lock (Seam.Gate)
            {
                ObjectDisposedException.ThrowIf(_released, this);
                if (_faulted) throw new InvalidOperationException("The hook is faulted.");
                if (_quiesceScope is not null || _quiesceInProgress || _releaseInProgress)
                    throw new InvalidOperationException("Cannot enable a hook while it is quiescing or releasing.");
                if (_installed)
                {
                    _memory.ExchangePointer(RouteSlotAddress, _replacementAddress);
                    _enabled = true;
                }
                else
                {
                    if (!_memory.Read(PatchAddress, _patch.Length).AsSpan().SequenceEqual(_original))
                        throw new InvalidOperationException("The target entry changed after Prepare; refusing to overwrite foreign code.");
                    try
                    {
                        _memory.Write(PatchAddress, _patch);
                        _installed = true;
                        _enabled = true; // Publish replacement only after the entry patch succeeds.
                        _memory.ExchangePointer(RouteSlotAddress, _replacementAddress);
                    }
                    catch (Exception installError)
                    {
                        try { _memory.Write(PatchAddress, _original); }
                        catch (Exception rollbackError)
                        {
                            _faulted = true;
                            throw new AggregateException("Hook installation and rollback failed; retain all resources and do not release them.", installError, rollbackError);
                        }
                        throw;
                    }
                }
            }
        }
        finally
        {
            try { patchScope?.Dispose(); }
            finally { lock (Seam.Gate) _enableInProgress = false; }
        }
    }

    public void Disable()
    {
        lock (Seam.Gate)
        {
            DisableCore();
        }
    }

    /// <summary>Disables the route and returns an exclusive scope for native work; does not release resources.</summary>
    public IDisposable Quiesce(ISeamPatchCoordinator? coordinator = null)
    {
        ISeamPatchCoordinator selected;
        lock (Seam.Gate)
            selected = BindCoordinator(coordinator);
        lock (Seam.Gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            if (!_installed) throw new InvalidOperationException("Only an installed hook needs quiescence.");
            if (_quiesceScope is not null) throw new InvalidOperationException("The hook is already quiesced.");
            if (_enableInProgress || _quiesceInProgress || _releaseInProgress)
                throw new InvalidOperationException("The hook is enabling, quiescing, or releasing.");
            _quiesceInProgress = true;
            if (_enabled)
            {
                _memory.ExchangePointer(RouteSlotAddress, OriginalAddress);
                _enabled = false;
            }
        }

        IDisposable? scope = null;
        try
        {
            scope = selected.EnterPatch(new SeamPatchContext(PatchAddress, OverwriteLength, SeamPatchOperation.Quiesce));
            lock (Seam.Gate)
            {
                if (_released || _quiesceScope is not null || !_quiesceInProgress)
                    throw new InvalidOperationException("Hook state changed while waiting to quiesce.");
                _quiesceScope = scope;
                _quiesceInProgress = false;
                return new QuiesceLease(this, scope);
            }
        }
        catch
        {
            scope?.Dispose();
            lock (Seam.Gate) _quiesceInProgress = false;
            throw;
        }
    }

    public void Release(ISeamPatchCoordinator? coordinator = null)
    {
        ISeamPatchCoordinator selected;
        lock (Seam.Gate)
        {
            if (_released) return;
            if (_quiesceScope is not null) throw new InvalidOperationException("Dispose the hook's Quiesce scope before Release.");
            if (_enableInProgress) throw new InvalidOperationException("The hook is being enabled.");
            if (_quiesceInProgress || _releaseInProgress)
                throw new InvalidOperationException("The hook is already quiescing or releasing.");
            if (_faulted) throw new InvalidOperationException("The hook is faulted; its native reachability is unknown and memory must remain retained.");
            selected = BindCoordinator(coordinator);
            _releaseInProgress = true;
            if (_installed && _enabled)
            {
                _memory.ExchangePointer(RouteSlotAddress, OriginalAddress);
                _enabled = false;
            }
        }

        IDisposable? patchScope = null;
        try
        {
            patchScope = selected.EnterPatch(new SeamPatchContext(PatchAddress, OverwriteLength, SeamPatchOperation.Remove));
            lock (Seam.Gate)
            {
                if (_released) return;
                if (!_installed)
                {
                    _memory.Dispose();
                    _bridge?.Release();
                    _released = true;
                    Seam.Active.Remove(PatchAddress);
                    return;
                }
                if (_enabled)
                {
                    _memory.ExchangePointer(RouteSlotAddress, OriginalAddress);
                    _enabled = false;
                }
                var current = _memory.Read(PatchAddress, _patch.Length);
                if (!current.AsSpan().SequenceEqual(_patch) &&
                    !(_restoreAttempted && current.AsSpan().SequenceEqual(_original)))
                    throw new InvalidOperationException("The entry bytes changed outside Seam; refusing to overwrite foreign code.");
                _restoreAttempted = true;
                try { _memory.Write(PatchAddress, _original); }
                catch (Exception restoreError)
                {
                    if (!_memory.Read(PatchAddress, _patch.Length).AsSpan().SequenceEqual(_original))
                    {
                        _faulted = true;
                        throw new InvalidOperationException("Restoring the hook entry failed and its state is uncertain; all relay/trampoline resources remain retained.", restoreError);
                    }
                    throw;
                }
                _installed = false;
                _memory.Dispose();
                _bridge?.Release();
                _released = true;
                Seam.Active.Remove(PatchAddress);
                GC.KeepAlive(_replacement);
                GC.KeepAlive(_targetMethod);
            }
        }
        finally
        {
            try { patchScope?.Dispose(); }
            finally { lock (Seam.Gate) _releaseInProgress = false; }
        }
    }

    public void Dispose()
    {
        lock (Seam.Gate)
        {
            // Dispose is intentionally an idempotent disable operation. Release is
            // the separate operation that restores the entry and frees native code.
            if (_released) return;
            DisableCore();
        }
    }

    private void DisableCore()
    {
        ObjectDisposedException.ThrowIf(_released, this);
        if (_faulted) throw new InvalidOperationException("The hook is faulted.");
        if (_quiesceInProgress || _quiesceScope is not null || _releaseInProgress)
            throw new InvalidOperationException("Cannot change routing while the hook is quiescing or releasing.");
        if (!_enabled) return;
        _memory.ExchangePointer(RouteSlotAddress, OriginalAddress);
        _enabled = false;
    }

    private ISeamPatchCoordinator BindCoordinator(ISeamPatchCoordinator? coordinator)
    {
        if (_coordinator is not null && coordinator is not null && !ReferenceEquals(_coordinator, coordinator))
            throw new InvalidOperationException("This hook is bound to a different patch coordinator.");
        _coordinator ??= coordinator;
        return Seam.RequireCoordinator(_coordinator);
    }

    private ISeamPatchCoordinator BindCoordinatorForOperation(ISeamPatchCoordinator? coordinator)
    {
        lock (Seam.Gate) return BindCoordinator(coordinator);
    }

    private sealed class QuiesceLease(SeamHook owner, IDisposable scope) : IDisposable
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private int _disposed;
        public void Dispose()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_thread != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("Quiesce scopes are thread-affine and cannot cross await.");
            lock (Seam.Gate)
            {
                if (!ReferenceEquals(owner._quiesceScope, scope)) throw new InvalidOperationException("Quiesce state is inconsistent.");
                owner._quiesceScope = null;
                scope.Dispose();
                Volatile.Write(ref _disposed, 1);
            }
        }
    }
}
