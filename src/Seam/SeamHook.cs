using System.Runtime.InteropServices;
using System.Reflection;
using SeamCore;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

/// <summary>
/// Owns an installed detour and its trampoline. Original pointers/delegates become invalid after disposal.
/// Installation and disposal require the caller to quiesce all calls to the target and trampoline.
/// </summary>
public sealed class SeamHook : IDisposable
{
    private readonly byte[] _original;
    private readonly byte[] _patch;
    private readonly Delegate _replacement;
    private readonly NativeMemory _memory;
    private readonly ManagedBridge? _bridge;
    private readonly MethodInfo? _targetMethod;
    private bool _installed = true;
    private bool _released;
    private bool _restoreAttempted;

    internal SeamHook(nint target, nint patchAddress, nint trampoline, byte[] original, byte[] patch,
        Delegate replacement, Delegate? originalDelegate, NativeMemory memory, ManagedBridge? bridge, MethodInfo? targetMethod, RuntimeEnvironment environment)
    {
        TargetAddress = target;
        PatchAddress = patchAddress;
        OriginalAddress = trampoline;
        _original = original;
        _patch = patch;
        _replacement = replacement;
        OriginalDelegate = originalDelegate;
        _memory = memory;
        _bridge = bridge;
        _targetMethod = targetMethod;
        Platform = environment.PublicPlatform;
        Architecture = environment.PublicArchitecture;
    }

    public nint TargetAddress { get; }
    public nint PatchAddress { get; }
    public nint OriginalAddress { get; }
    public Delegate? OriginalDelegate { get; }
    public SeamPlatform Platform { get; }
    public SeamArchitecture Architecture { get; }
    public int OverwriteLength => _original.Length;
    public bool IsInstalled { get { lock (Seam.Gate) return _installed; } }

    public TDelegate GetOriginal<TDelegate>() where TDelegate : Delegate
    {
        lock (Seam.Gate)
        {
            ObjectDisposedException.ThrowIf(!_installed, this);
            return OriginalDelegate is null ? Marshal.GetDelegateForFunctionPointer<TDelegate>(OriginalAddress)
                : OriginalDelegate as TDelegate ?? throw new ArgumentException("Use the same delegate type supplied for the managed replacement.");
        }
    }

    public void Dispose()
    {
        lock (Seam.Gate)
        {
            if (_released)
                return;
            if (_installed)
            {
                var current = _memory.Read(PatchAddress, _patch.Length);
                if (!current.AsSpan().SequenceEqual(_patch) &&
                    !(_restoreAttempted && current.AsSpan().SequenceEqual(_original)))
                    throw new InvalidOperationException("The patched bytes have changed outside Seam. Refusing to overwrite another patch; this hook remains installed.");
                _restoreAttempted = true;
                _memory.Write(PatchAddress, _original);
                Seam.Active.Remove(PatchAddress);
                _installed = false;
            }
            try
            {
                _memory.Dispose();
                _released = true;
            }
            finally
            {
                _bridge?.Release();
            }
            GC.KeepAlive(_replacement);
            GC.KeepAlive(_targetMethod);
        }
    }
}
