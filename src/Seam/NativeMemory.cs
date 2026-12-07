using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SeamCore;

/// <summary>Owns executable mappings and performs operating-system protected memory access.</summary>
internal sealed unsafe class NativeMemory : IDisposable
{
    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04, PageExecuteRead = 0x20, PageExecuteReadWrite = 0x40;
    private const int ProtRead = 1, ProtWrite = 2, ProtExec = 4;
    private readonly RuntimePlatform _platform;
    private readonly InstructionSet _architecture;
    private readonly Dictionary<nint, int> _allocations = new();
    private readonly List<ExecutableRegion> _executableRegions = [];
    private readonly object _gate = new();
    private static readonly Lazy<LinuxLibC> LinuxRuntime = new(() => new LinuxLibC());
    private readonly int _allocationGranularity;
    private nint _cacheHelper;
    private bool _disposed;

    public NativeMemory(RuntimePlatform platform, InstructionSet architecture)
    {
        _platform = platform;
        _architecture = architecture;
        PageSize = Environment.SystemPageSize;
        if (platform == RuntimePlatform.Windows)
        {
            GetSystemInfo(out var info);
            _allocationGranularity = checked((int)info.AllocationGranularity);
        }
        else
        {
            _allocationGranularity = PageSize;
        }
    }

    public int PageSize { get; }

    public nint Allocate(int size, nint near = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int length = AlignSize(size);
        lock (_gate)
        {
            nint result;
            if (near == 0)
            {
                result = AllocateAt(0, length);
            }
            else
            {
                ValidateRange(near, 1);
                // Keep a small margin for instruction lengths and trampoline literals.
                ulong distance = _architecture == InstructionSet.Arm64
                    ? 128UL * 1024 * 1024 - 65536
                    : int.MaxValue - 65536UL;
                ulong center = Address(near);
                ulong maximum = IntPtr.Size == 4 ? uint.MaxValue : (ulong)long.MaxValue;
                ulong low = Math.Max((ulong)_allocationGranularity, center > distance ? center - distance : 0);
                ulong high = Math.Min(maximum - (ulong)length, center + Math.Min(distance, maximum - center));

                result = AllocateAt(near, length);
                if (result != 0 && !InRange(result, low, high))
                {
                    ReleaseMapping(result, length);
                    result = 0;
                }

                if (result == 0)
                {
                    foreach (ulong candidate in NearCandidates(center, low, high, length))
                    {
                        result = AllocateAt(Pointer(candidate), length);
                        if (result == 0)
                            continue;
                        if (InRange(result, low, high))
                            break;
                        ReleaseMapping(result, length);
                        result = 0;
                    }
                }

                if (result == 0)
                    throw new InvalidOperationException($"Cannot allocate {length} bytes within the {_architecture} branch range of 0x{center:X}. The address space may be fragmented or executable mappings may be restricted.");
            }

            if (result == 0)
                throw NativeError("Allocating trampoline memory");
            _allocations.Add(result, length);
            return result;
        }
    }

    public void Free(nint address, int size)
    {
        if (address == 0)
            return;
        lock (_gate)
        {
            if (!_allocations.TryGetValue(address, out int length))
                throw new ArgumentException("The address is not owned by this memory allocator.", nameof(address));
            if (size <= 0 || size > length)
                throw new ArgumentOutOfRangeException(nameof(size));
            ReleaseMapping(address, length);
            _allocations.Remove(address);
            _executableRegions.RemoveAll(region => region.Allocation == address);
            if (_cacheHelper == address)
                _cacheHelper = 0;
        }
    }

    public byte[] Read(nint address, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
            return [];
        ValidateRange(address, count);
        // procfs can bypass page read permissions, so check the mapping before
        // using it as a fallback as well as letting the OS validate the copy.
        _ = GetProtectionRegions(address, count);
        // The OS performs the actual read, so a concurrent unmap reports an error instead
        // of causing an unmanaged access violation in a managed Span copy.
        byte[] bytes = new byte[count];
        fixed (byte* destination = bytes)
        {
            if (_platform == RuntimePlatform.Windows)
            {
                if (!ReadProcessMemory(GetCurrentProcess(), address, destination, (nuint)count, out nuint read) || read != (nuint)count)
                    throw NativeError($"Reading {count} bytes at 0x{Address(address):X}");
            }
            else if (_platform == RuntimePlatform.MacOS)
            {
                int status = mach_vm_read_overwrite(mach_task_self(), Address(address), (ulong)count, Address((nint)destination), out ulong read);
                if (status != 0 || read != (ulong)count)
                    throw new InvalidOperationException($"mach_vm_read_overwrite failed at 0x{Address(address):X} (Mach error {status}).");
            }
            else
            {
                ReadLinux(address, destination, count);
            }
        }
        return bytes;
    }

    /// <summary>
    /// Reads at most <paramref name="maximumCount"/> bytes without crossing an unreadable
    /// mapping. The operating system still validates the final copy against concurrent unmaps.
    /// </summary>
    public byte[] ReadAvailable(nint address, int maximumCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCount);
        if (maximumCount == 0)
            return [];
        ValidateRange(address, maximumCount);
        ulong cursor = Address(address);
        int count = 0;
        if (_platform is RuntimePlatform.Linux or RuntimePlatform.Android)
        {
            foreach (var mapping in ReadLinuxMaps())
            {
                if (mapping.End <= cursor)
                    continue;
                if (mapping.Start > cursor || (mapping.Protection & ProtRead) == 0)
                    break;
                int available = (int)Math.Min((ulong)(maximumCount - count), mapping.End - cursor);
                count += available;
                cursor += (uint)available;
                if (count == maximumCount)
                    break;
            }
        }
        else
        {
            while (count < maximumCount)
            {
                Mapping mapping;
                try { mapping = QueryRegion(cursor); }
                catch (InvalidOperationException) when (count > 0) { break; }
                if (mapping.Start > cursor || mapping.End <= cursor || !IsReadable(mapping.Protection))
                    break;
                int available = (int)Math.Min((ulong)(maximumCount - count), mapping.End - cursor);
                count += available;
                cursor += (uint)available;
            }
        }
        if (count == 0)
            throw new InvalidOperationException($"Memory at 0x{Address(address):X} is not readable.");
        return Read(address, count);
    }

    /// <summary>
    /// Atomically changes a naturally aligned pointer in an owned, unsealed data page.
    /// The allocation must not be protected or unmapped outside this allocator.
    /// The exchange performs no protection changes or instruction-cache operations.
    /// </summary>
    public nint ExchangePointer(nint address, nint value)
    {
        lock (_gate)
        {
            ValidateWritablePointer(address);
            return Interlocked.Exchange(ref *(nint*)address, value);
        }
    }

    /// <summary>Acquires a naturally aligned pointer from an owned, unsealed data page.</summary>
    public nint ReadPointer(nint address)
    {
        lock (_gate)
        {
            ValidateWritablePointer(address);
            return Volatile.Read(ref *(nint*)address);
        }
    }

    public void Write(nint address, ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.IsEmpty)
            return;
        ValidateRange(address, data.Length);
        lock (_gate)
        {
            List<ProtectionRegion> regions = GetProtectionRegions(address, data.Length);
            var changed = new List<ProtectionRegion>(regions.Count);
            Exception? operationError = null;
            try
            {
                foreach (var region in regions)
                {
                    SetWritable(region);
                    changed.Add(region);
                }

                fixed (byte* source = data)
                {
                    if (_platform == RuntimePlatform.Windows)
                    {
                        if (!WriteProcessMemory(GetCurrentProcess(), address, source, (nuint)data.Length, out nuint written) || written != (nuint)data.Length)
                            throw NativeError($"Writing {data.Length} bytes at 0x{Address(address):X}");
                    }
                    else
                    {
                        Buffer.MemoryCopy(source, (void*)address, data.Length, data.Length);
                    }
                }
            }
            catch (Exception error)
            {
                operationError = error;
                throw;
            }
            finally
            {
                List<Exception>? restoreErrors = null;
                for (int i = changed.Count - 1; i >= 0; i--)
                {
                    try { RestoreProtection(changed[i]); }
                    catch (Exception error) { (restoreErrors ??= []).Add(error); }
                }
                if (restoreErrors is not null)
                {
                    if (operationError is not null)
                        restoreErrors.Insert(0, operationError);
                    throw new AggregateException("Restoring memory protection failed; the affected pages may remain writable.", restoreErrors);
                }
            }
            FlushInstructionCache(address, data.Length);
        }
    }

    public void SealExecutable(nint address, int size)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        if ((Address(address) & ((ulong)PageSize - 1)) != 0)
            throw new ArgumentException("An executable range must start at a page boundary.", nameof(address));
        int length = AlignSize(size);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            nint allocation = FindOwnedAllocation(address, length);
            // Reserve the bookkeeping before making any page executable. A failed native
            // protection/flush operation remains conservatively sealed to pointer exchanges.
            _executableRegions.Add(new ExecutableRegion(allocation, address, length));
            if (_platform == RuntimePlatform.Windows)
            {
                if (!VirtualProtect(address, (nuint)length, PageExecuteRead, out _))
                    throw NativeError("Making trampoline memory executable");
            }
            else if (MProtect(address, (nuint)length, ProtRead | ProtExec) != 0)
            {
                throw ExecutableMemoryError("Making trampoline memory executable");
            }
            FlushInstructionCache(address, size);
        }
    }

    public void FlushInstructionCache(nint address, int size)
    {
        if (size <= 0)
            return;
        if (_platform == RuntimePlatform.Windows)
        {
            if (!WindowsFlushInstructionCache(GetCurrentProcess(), address, (nuint)size))
                throw NativeError("Flushing the instruction cache");
        }
        else if (_platform == RuntimePlatform.MacOS)
        {
            sys_icache_invalidate(address, (nuint)size);
        }
        else if (_architecture == InstructionSet.Arm64)
        {
            lock (_gate)
            {
                EnsureArm64CacheHelper();
                ((delegate* unmanaged<nint, nuint, void>)_cacheHelper)(address, (nuint)size);
            }
        }
        // x86 and x64 have coherent instruction/data caches. The caller still owns
        // synchronization with threads executing the bytes being modified.
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            List<Exception>? errors = null;
            foreach (var allocation in _allocations.ToArray())
            {
                try
                {
                    ReleaseMapping(allocation.Key, allocation.Value);
                    _allocations.Remove(allocation.Key);
                    _executableRegions.RemoveAll(region => region.Allocation == allocation.Key);
                }
                catch (Exception error) { (errors ??= []).Add(error); }
            }
            _cacheHelper = 0;
            _disposed = _allocations.Count == 0;
            if (errors is not null)
                throw new AggregateException("Releasing executable memory failed.", errors);
        }
    }

    private void EnsureArm64CacheHelper()
    {
        if (_cacheHelper != 0)
            return;
        // A newly executable anonymous mapping is synchronized by Linux when
        // mprotect installs executable PTEs. That bootstraps this cache routine.
        // Four-byte steps intentionally avoid assuming a particular cache-line size.
        ReadOnlySpan<uint> instructions =
        [
            0x8B010001, // add x1, x0, x1
            0xAA0003E2, // mov x2, x0
            0xD50B7B22, // dc cvau, x2
            0x91001042, // add x2, x2, #4
            0xEB01005F, // cmp x2, x1
            0x54FFFFA3, // b.lo -12
            0xD5033B9F, // dsb ish
            0xAA0003E2, // mov x2, x0
            0xD50B7522, // ic ivau, x2
            0x91001042, // add x2, x2, #4
            0xEB01005F, // cmp x2, x1
            0x54FFFFA3, // b.lo -12
            0xD5033B9F, // dsb ish
            0xD5033FDF, // isb
            0xD65F03C0, // ret
        ];
        nint mapping = AllocateAt(0, PageSize);
        if (mapping == 0)
            throw ExecutableMemoryError("Allocating the ARM64 cache synchronization routine");
        try
        {
            MemoryMarshal.AsBytes(instructions).CopyTo(new Span<byte>((void*)mapping, instructions.Length * sizeof(uint)));
            if (MProtect(mapping, (nuint)PageSize, ProtRead | ProtExec) != 0)
                throw ExecutableMemoryError("Making the ARM64 cache synchronization routine executable");
            _allocations.Add(mapping, PageSize);
            _executableRegions.Add(new ExecutableRegion(mapping, mapping, PageSize));
            _cacheHelper = mapping;
        }
        catch
        {
            ReleaseMapping(mapping, PageSize);
            _allocations.Remove(mapping);
            _executableRegions.RemoveAll(region => region.Allocation == mapping);
            throw;
        }
    }

    private List<ProtectionRegion> GetProtectionRegions(nint address, int size)
    {
        ulong begin = Address(address) & ~((ulong)PageSize - 1);
        ulong end = AlignUp(checked(Address(address) + (ulong)size), (ulong)PageSize);
        var result = new List<ProtectionRegion>();
        if (_platform is RuntimePlatform.Linux or RuntimePlatform.Android)
        {
            ulong cursor = begin;
            foreach (var mapping in ReadLinuxMaps())
            {
                if (mapping.End <= cursor)
                    continue;
                if (mapping.Start > cursor)
                    break;
                ulong regionEnd = Math.Min(mapping.End, end);
                if ((mapping.Protection & ProtRead) == 0)
                    throw new InvalidOperationException($"Memory at 0x{cursor:X} is not readable.");
                result.Add(new ProtectionRegion(Pointer(cursor), checked((nuint)(regionEnd - cursor)), (uint)mapping.Protection));
                cursor = regionEnd;
                if (cursor == end)
                    return result;
            }
            throw new InvalidOperationException($"The memory range 0x{begin:X}–0x{end:X} contains unmapped pages.");
        }

        for (ulong cursor = begin; cursor < end;)
        {
            var mapping = QueryRegion(cursor);
            if (mapping.Start > cursor || mapping.End <= cursor || !IsReadable(mapping.Protection))
                throw new InvalidOperationException($"Memory at 0x{cursor:X} is not readable.");
            ulong regionEnd = Math.Min(mapping.End, end);
            result.Add(new ProtectionRegion(Pointer(cursor), checked((nuint)(regionEnd - cursor)), mapping.Protection));
            cursor = regionEnd;
        }
        return result;
    }

    private void SetWritable(ProtectionRegion region)
    {
        if (_platform == RuntimePlatform.Windows)
        {
            uint basic = region.Protection & 0xFF;
            uint protection = basic is 0x10 or 0x20 or 0x40 or 0x80 ? PageExecuteReadWrite : PageReadWrite;
            if (!VirtualProtect(region.Address, region.Size, protection, out _))
                throw NativeError("Temporarily making a code page writable");
        }
        else if (MProtect(region.Address, region.Size, (int)region.Protection | ProtWrite) != 0)
        {
            // A file-backed Mach mapping may require a private COW copy before
            // it can be modified. The kernel still applies code-signing policy.
            if (_platform == RuntimePlatform.MacOS &&
                mach_vm_protect(mach_task_self(), Address(region.Address), (ulong)region.Size, 0,
                    (int)region.Protection | ProtWrite | 0x10 /* VM_PROT_COPY */) == 0)
                return;
            throw ExecutableMemoryError("Temporarily making a code page writable");
        }
    }

    private void RestoreProtection(ProtectionRegion region)
    {
        if (_platform == RuntimePlatform.Windows)
        {
            if (!VirtualProtect(region.Address, region.Size, region.Protection, out _))
                throw NativeError("Restoring a code page's original protection");
        }
        else if (MProtect(region.Address, region.Size, (int)region.Protection) != 0)
        {
            throw NativeError("Restoring a code page's original protection");
        }
    }

    private IEnumerable<ulong> NearCandidates(ulong center, ulong low, ulong high, int length)
    {
        var candidates = new List<ulong>();
        ulong alignment = (ulong)_allocationGranularity;
        if (_platform is RuntimePlatform.Linux or RuntimePlatform.Android)
        {
            ulong cursor = low;
            foreach (var mapping in ReadLinuxMaps())
            {
                if (mapping.End <= low)
                    continue;
                if (mapping.Start > high)
                    break;
                AddGap(cursor, Math.Min(mapping.Start, high + (ulong)length));
                cursor = Math.Max(cursor, mapping.End);
            }
            AddGap(cursor, high + (ulong)length);
        }
        else
        {
            ulong cursor = low;
            int queries = 0;
            while (cursor <= high && queries++ < 1_000_000)
            {
                Mapping region;
                try { region = QueryRegion(cursor, allowFree: true); }
                catch (InvalidOperationException) { break; }
                if (_platform == RuntimePlatform.Windows)
                {
                    if (region.Protection == uint.MaxValue)
                        AddGap(Math.Max(cursor, region.Start), Math.Min(region.End, high + (ulong)length));
                }
                else
                {
                    AddGap(cursor, Math.Min(region.Start, high + (ulong)length));
                }
                if (region.End <= cursor)
                    break;
                cursor = region.End;
            }
            // macOS mach_vm_region reports the next occupied mapping; a final
            // unmapped tail can therefore terminate the query with KERN_INVALID_ADDRESS.
            if (_platform == RuntimePlatform.MacOS && cursor <= high)
                AddGap(cursor, high + (ulong)length);
        }
        return candidates.Distinct().OrderBy(value => value > center ? value - center : center - value);

        void AddGap(ulong start, ulong end)
        {
            start = AlignUp(Math.Max(start, low), alignment);
            if (end <= start || end - start < (ulong)length || start > high)
                return;
            ulong latest = Math.Min(high, end - (ulong)length) & ~(alignment - 1);
            if (latest < start)
                return;
            candidates.Add(Math.Clamp(center & ~(alignment - 1), start, latest));
            candidates.Add(start);
            candidates.Add(latest);
        }
    }

    private Mapping QueryRegion(ulong address, bool allowFree = false)
    {
        if (_platform == RuntimePlatform.Windows)
        {
            byte* info = stackalloc byte[48];
            if (VirtualQuery(Pointer(address), info, (nuint)(IntPtr.Size == 8 ? 48 : 28)) == 0)
                throw NativeError($"Querying memory at 0x{address:X}");
            ulong begin = IntPtr.Size == 8 ? *(ulong*)info : *(uint*)info;
            ulong size = IntPtr.Size == 8 ? *(ulong*)(info + 24) : *(uint*)(info + 12);
            uint state = *(uint*)(info + (IntPtr.Size == 8 ? 32 : 16));
            uint protection = *(uint*)(info + (IntPtr.Size == 8 ? 36 : 20));
            if (state != MemCommit)
            {
                if (allowFree)
                    return new Mapping(begin, checked(begin + size), state == 0x10000 ? uint.MaxValue : 0);
                throw new InvalidOperationException($"Memory at 0x{address:X} is not committed.");
            }
            return new Mapping(begin, checked(begin + size), protection);
        }

        ulong regionAddress = address, regionSize = 0;
        int* information = stackalloc int[16];
        uint count = 9;
        uint task = mach_task_self();
        int status = mach_vm_region(task, ref regionAddress, ref regionSize, 9, information, ref count, out uint objectName);
        if (objectName != 0)
            _ = mach_port_deallocate(task, objectName);
        if (status != 0)
            throw new InvalidOperationException($"mach_vm_region failed at 0x{address:X} (Mach error {status}).");
        if (!allowFree && regionAddress > address)
            throw new InvalidOperationException($"Memory at 0x{address:X} is not mapped.");
        return new Mapping(regionAddress, checked(regionAddress + regionSize), (uint)information[0]);
    }

    private bool IsReadable(uint protection) => _platform == RuntimePlatform.Windows
        ? (protection & 0x100) == 0 && (protection & 0xFF) is 0x02 or 0x04 or 0x08 or 0x20 or 0x40 or 0x80
        : (protection & ProtRead) != 0;

    private static List<Mapping> ReadLinuxMaps()
    {
        var mappings = new List<Mapping>();
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            int dash = line.IndexOf('-'), space = line.IndexOf(' ');
            if (dash < 0 || space < dash || line.Length < space + 4)
                throw new InvalidOperationException("The operating system returned an invalid /proc/self/maps entry.");
            ulong start = Convert.ToUInt64(line[..dash], 16);
            ulong end = Convert.ToUInt64(line[(dash + 1)..space], 16);
            int permissions = (line[space + 1] == 'r' ? ProtRead : 0)
                            | (line[space + 2] == 'w' ? ProtWrite : 0)
                            | (line[space + 3] == 'x' ? ProtExec : 0);
            mappings.Add(new Mapping(start, end, (uint)permissions));
        }
        return mappings;
    }

    private void ReadLinux(nint address, byte* destination, int count)
    {
        IOVector local = new((nint)destination, (nuint)count);
        IOVector remote = new(address, (nuint)count);
        try
        {
            nint read = _platform == RuntimePlatform.Android
                ? AndroidProcessVmRead(Environment.ProcessId, &local, 1, &remote, 1, 0)
                : LinuxProcessVmRead(Environment.ProcessId, &local, 1, &remote, 1, 0);
            if (read == count)
                return;
        }
        catch (EntryPointNotFoundException) { }
        // Some Android releases do not expose process_vm_readv and some sandboxes
        // block it. Reading self through procfs is another kernel-validated route.
        try
        {
            using var handle = File.OpenHandle("/proc/self/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new Span<byte>(destination, count);
            int total = 0;
            while (total < count)
            {
                int read = RandomAccess.Read(handle, buffer[total..], checked((long)Address(address) + total));
                if (read == 0)
                    throw new IOException("The process memory read ended before the requested range.");
                total += read;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Cannot safely read {count} bytes at 0x{Address(address):X}; process_vm_readv and /proc/self/mem are unavailable.", error);
        }
    }

    private nint AllocateAt(nint address, int length)
    {
        if (_platform == RuntimePlatform.Windows)
            return VirtualAlloc(address, (nuint)length, MemReserve | MemCommit, PageReadWrite);
        int flags = 0x02 | (_platform == RuntimePlatform.MacOS ? 0x1000 : 0x20);
        nint result = _platform switch
        {
            RuntimePlatform.MacOS => MacMMap(address, (nuint)length, ProtRead | ProtWrite, flags, -1, 0),
            RuntimePlatform.Android => AndroidMMap(address, (nuint)length, ProtRead | ProtWrite, flags, -1, 0),
            _ => LinuxMMap(address, (nuint)length, ProtRead | ProtWrite, flags, -1, 0),
        };
        return result == -1 ? 0 : result;
    }

    private void ReleaseMapping(nint address, int length)
    {
        bool ok = _platform switch
        {
            RuntimePlatform.Windows => VirtualFree(address, 0, MemRelease),
            RuntimePlatform.MacOS => MacMUnmap(address, (nuint)length) == 0,
            RuntimePlatform.Android => AndroidMUnmap(address, (nuint)length) == 0,
            _ => LinuxMUnmap(address, (nuint)length) == 0,
        };
        if (!ok)
            throw NativeError("Releasing trampoline memory");
    }

    private int MProtect(nint address, nuint length, int protection) => _platform switch
    {
        RuntimePlatform.MacOS => MacMProtect(address, length, protection),
        RuntimePlatform.Android => AndroidMProtect(address, length, protection),
        _ => LinuxMProtect(address, length, protection),
    };

    private int AlignSize(int size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return checked((int)AlignUp((ulong)size, (ulong)PageSize));
    }

    private nint FindOwnedAllocation(nint address, int length)
    {
        ulong start = Address(address);
        foreach (var allocation in _allocations)
        {
            ulong offset = unchecked(start - Address(allocation.Key));
            if (offset <= (uint)allocation.Value && (ulong)length <= (uint)allocation.Value - offset)
                return allocation.Key;
        }
        throw new ArgumentException("The complete range must belong to this memory allocator.", nameof(address));
    }

    private void ValidateWritablePointer(nint address)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((Address(address) & (uint)(IntPtr.Size - 1)) != 0)
            throw new ArgumentException("The pointer slot must be naturally aligned.", nameof(address));
        nint allocation = FindOwnedAllocation(address, IntPtr.Size);
        ulong start = Address(address);
        foreach (var region in _executableRegions)
        {
            if (region.Allocation != allocation)
                continue;
            if (start < Address(region.Address) + (uint)region.Length && Address(region.Address) < start + (uint)IntPtr.Size)
                throw new InvalidOperationException("A pointer slot must remain in a writable data page, outside executable code pages.");
        }
    }

    private static void ValidateRange(nint address, int count)
    {
        if (address == 0)
            throw new ArgumentNullException(nameof(address));
        ulong start = Address(address);
        ulong maximum = IntPtr.Size == 4 ? uint.MaxValue : (ulong)long.MaxValue;
        if (start > maximum || (ulong)count > maximum - start)
            throw new ArgumentOutOfRangeException(nameof(count), "The memory range overflows the process address space.");
    }

    private static ulong Address(nint address) => (ulong)(nuint)address;
    private static nint Pointer(ulong address) => unchecked((nint)(nuint)address);
    private static ulong AlignUp(ulong value, ulong alignment) => checked(value + alignment - 1) & ~(alignment - 1);
    private static bool InRange(nint address, ulong low, ulong high) => Address(address) >= low && Address(address) <= high;
    private static Exception NativeError(string operation) => new InvalidOperationException($"{operation} failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}.");
    private Exception ExecutableMemoryError(string operation) => new PlatformNotSupportedException(
        $"{operation} failed on {_platform}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}. " +
        (_platform == RuntimePlatform.MacOS
            ? "Hardened Runtime, code signing, and MAP_JIT restrictions can forbid inline hooks. This allocator requires ordinary anonymous executable mappings and writable code pages; it does not bypass those restrictions."
            : "The process security policy must permit anonymous executable mappings and temporary writes to code pages."));

    private readonly record struct ProtectionRegion(nint Address, nuint Size, uint Protection);
    private readonly record struct ExecutableRegion(nint Allocation, nint Address, int Length);
    private readonly record struct Mapping(ulong Start, ulong End, uint Protection);

    // Loading the host C runtime directly supports both glibc and musl without
    // installing an assembly-wide DllImportResolver in the consumer's process.
    private sealed class LinuxLibC
    {
        private readonly nint _handle;
        private readonly delegate* unmanaged[Cdecl]<nint, nuint, int, int, int, nint, nint> _mmap;
        private readonly delegate* unmanaged[Cdecl]<nint, nuint, int, int, int, long, nint> _mmap64;
        private readonly delegate* unmanaged[Cdecl]<nint, nuint, int> _munmap;
        private readonly delegate* unmanaged[Cdecl]<nint, nuint, int, int> _mprotect;
        private readonly delegate* unmanaged[Cdecl]<int, IOVector*, nuint, IOVector*, nuint, nuint, nint> _read;
        private readonly delegate* unmanaged[Cdecl]<int*> _errno;

        public LinuxLibC()
        {
            string[] candidates =
            [
                "libc.so.6", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1", "libc.musl-i386.so.1",
                "/lib/ld-musl-x86_64.so.1", "/lib/ld-musl-aarch64.so.1", "/lib/ld-musl-i386.so.1", "libc",
            ];
            foreach (string candidate in candidates)
            {
                if (!NativeLibrary.TryLoad(candidate, out nint handle))
                    continue;
                if (!NativeLibrary.TryGetExport(handle, "mmap", out nint mmap) ||
                    !NativeLibrary.TryGetExport(handle, "munmap", out nint munmap) ||
                    !NativeLibrary.TryGetExport(handle, "mprotect", out nint mprotect) ||
                    !NativeLibrary.TryGetExport(handle, "__errno_location", out nint errno))
                {
                    NativeLibrary.Free(handle);
                    continue;
                }
                _handle = handle;
                // off_t is 32-bit for glibc's ordinary i386 mmap, but 64-bit
                // for musl even on i386. Prefer the explicit wide ABI when
                // exported; musl's ordinary mmap also has that wide ABI.
                bool hasMMap64 = NativeLibrary.TryGetExport(handle, "mmap64", out nint mmap64);
                bool isGlibc = NativeLibrary.TryGetExport(handle, "gnu_get_libc_version", out _);
                if (hasMMap64 || IntPtr.Size == 8 || !isGlibc)
                    _mmap64 = (delegate* unmanaged[Cdecl]<nint, nuint, int, int, int, long, nint>)(hasMMap64 ? mmap64 : mmap);
                else
                    _mmap = (delegate* unmanaged[Cdecl]<nint, nuint, int, int, int, nint, nint>)mmap;
                _munmap = (delegate* unmanaged[Cdecl]<nint, nuint, int>)munmap;
                _mprotect = (delegate* unmanaged[Cdecl]<nint, nuint, int, int>)mprotect;
                _errno = (delegate* unmanaged[Cdecl]<int*>)errno;
                NativeLibrary.TryGetExport(handle, "process_vm_readv", out nint read);
                _read = (delegate* unmanaged[Cdecl]<int, IOVector*, nuint, IOVector*, nuint, nuint, nint>)read;
                return;
            }
            throw new PlatformNotSupportedException("Cannot locate the host glibc or musl C runtime required for executable memory management.");
        }

        public nint MMap(nint address, nuint size, int protection, int flags, int fd, nint offset)
        {
            nint result = _mmap64 != null
                ? _mmap64(address, size, protection, flags, fd, (long)offset)
                : _mmap(address, size, protection, flags, fd, offset);
            Marshal.SetLastPInvokeError(*_errno());
            return result;
        }

        public int MUnmap(nint address, nuint size)
        {
            int result = _munmap(address, size);
            Marshal.SetLastPInvokeError(*_errno());
            return result;
        }

        public int MProtect(nint address, nuint size, int protection)
        {
            int result = _mprotect(address, size, protection);
            Marshal.SetLastPInvokeError(*_errno());
            return result;
        }

        public nint Read(int pid, IOVector* local, nuint localCount, IOVector* remote, nuint remoteCount, nuint flags)
        {
            if (_read == null)
                return -1;
            nint result = _read(pid, local, localCount, remote, remoteCount, flags);
            Marshal.SetLastPInvokeError(*_errno());
            return result;
        }
    }

    private static nint LinuxMMap(nint address, nuint length, int protection, int flags, int fd, nint offset)
        => LinuxRuntime.Value.MMap(address, length, protection, flags, fd, offset);
    private static int LinuxMUnmap(nint address, nuint length) => LinuxRuntime.Value.MUnmap(address, length);
    private static int LinuxMProtect(nint address, nuint length, int protection) => LinuxRuntime.Value.MProtect(address, length, protection);
    private static nint LinuxProcessVmRead(int pid, IOVector* local, nuint localCount, IOVector* remote, nuint remoteCount, nuint flags)
        => LinuxRuntime.Value.Read(pid, local, localCount, remote, remoteCount, flags);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct IOVector(nint address, nuint length)
    {
        public readonly nint Address = address;
        public readonly nuint Length = length;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemInfo
    {
        public ushort ProcessorArchitecture, Reserved;
        public uint PageSize;
        public nint MinimumApplicationAddress, MaximumApplicationAddress;
        public nuint ActiveProcessorMask;
        public uint NumberOfProcessors, ProcessorType, AllocationGranularity;
        public ushort ProcessorLevel, ProcessorRevision;
    }

    [DllImport("kernel32.dll")] private static extern void GetSystemInfo(out SystemInfo info);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protection);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool VirtualFree(nint address, nuint size, uint type);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint oldProtection);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nuint VirtualQuery(nint address, void* information, nuint informationSize);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReadProcessMemory(nint process, nint address, void* buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WriteProcessMemory(nint process, nint address, void* buffer, nuint size, out nuint written);
    [DllImport("kernel32.dll", EntryPoint = "FlushInstructionCache", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool WindowsFlushInstructionCache(nint process, nint address, nuint size);

    [DllImport("libc.so", EntryPoint = "mmap", SetLastError = true)] private static extern nint AndroidMMap(nint address, nuint length, int protection, int flags, int fd, nint offset);
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mmap", SetLastError = true)] private static extern nint MacMMap(nint address, nuint length, int protection, int flags, int fd, nint offset);
    [DllImport("libc.so", EntryPoint = "munmap", SetLastError = true)] private static extern int AndroidMUnmap(nint address, nuint length);
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "munmap", SetLastError = true)] private static extern int MacMUnmap(nint address, nuint length);
    [DllImport("libc.so", EntryPoint = "mprotect", SetLastError = true)] private static extern int AndroidMProtect(nint address, nuint length, int protection);
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mprotect", SetLastError = true)] private static extern int MacMProtect(nint address, nuint length, int protection);
    [DllImport("libc.so", EntryPoint = "process_vm_readv", SetLastError = true)] private static extern nint AndroidProcessVmRead(int pid, IOVector* local, nuint localCount, IOVector* remote, nuint remoteCount, nuint flags);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern uint mach_task_self();
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int mach_vm_region(uint task, ref ulong address, ref ulong size, int flavor, int* information, ref uint count, out uint objectName);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int mach_vm_read_overwrite(uint task, ulong address, ulong size, ulong destination, out ulong read);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int mach_vm_protect(uint task, ulong address, ulong size, int setMaximum, int protection);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int mach_port_deallocate(uint task, uint name);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern void sys_icache_invalidate(nint address, nuint size);
}
