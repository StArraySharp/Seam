using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SeamCore;
using Xunit;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

namespace SeamTests;

public sealed class NativeMemoryRouteTests
{
    [Fact]
    public void SealingCodePageLeavesRoutePageWritable()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint allocation = memory.Allocate(checked(memory.PageSize * 2));
        byte[] code = [0x10, 0x20, 0x30, 0x40];
        memory.Write(allocation, code);
        nint slot = allocation + memory.PageSize;
        Assert.Equal(0, memory.ExchangePointer(slot, (nint)123));
        memory.SealExecutable(allocation, memory.PageSize);

        Assert.Equal(123, memory.ReadPointer(slot));
        Assert.Equal(123, memory.ExchangePointer(slot, (nint)456));
        Assert.Equal(456, memory.ReadPointer(slot));
        Assert.Equal(code, memory.Read(allocation, code.Length));
        Assert.Throws<InvalidOperationException>(() => memory.ExchangePointer(allocation, (nint)42));
        Assert.Throws<InvalidOperationException>(() => memory.ReadPointer(allocation));
    }

    [Fact]
    public void SealingAlignedSubrangeRoundsOnlyThatRange()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint allocation = memory.Allocate(checked(memory.PageSize * 3));
        memory.SealExecutable(allocation + memory.PageSize, 1);

        Assert.Equal(0, memory.ExchangePointer(allocation, (nint)11));
        Assert.Equal(0, memory.ExchangePointer(allocation + memory.PageSize * 2, (nint)22));
        Assert.Equal(11, memory.ReadPointer(allocation));
        Assert.Equal(22, memory.ReadPointer(allocation + memory.PageSize * 2));
        Assert.Throws<InvalidOperationException>(() => memory.ExchangePointer(allocation + memory.PageSize, (nint)33));
        Assert.Throws<InvalidOperationException>(() => memory.ExchangePointer(allocation + memory.PageSize * 2 - IntPtr.Size, (nint)33));
    }

    [Fact]
    public async Task AtomicRoutesNeverExposeATornPointerToIndependentReaders()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint allocation = memory.Allocate(checked(memory.PageSize * 2));
        nint slot = allocation + memory.PageSize;
        nint first = IntPtr.Size == 8 ? unchecked((nint)0x1111111122222222L) : (nint)0x11223344;
        nint second = IntPtr.Size == 8 ? unchecked((nint)0x3333333344444444L) : (nint)0x55667711;
        memory.ExchangePointer(slot, first);
        memory.SealExecutable(allocation, memory.PageSize);
        var invalid = new ConcurrentQueue<nint>();
        using var start = new ManualResetEventSlim(false);
        Task[] writers = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            start.Wait();
            for (int index = 0; index < 20_000; index++)
            {
                nint previous = memory.ExchangePointer(slot, ((index + worker) & 1) == 0 ? first : second);
                if (previous != first && previous != second)
                    invalid.Enqueue(previous);
            }
        })).ToArray();
        Task reader = Task.Run(() =>
        {
            start.Wait();
            for (int index = 0; index < 100_000; index++)
            {
                // Deliberately bypass the allocator lock, like the native relay does.
                nint value = ReadPointerWithoutAllocatorLock(slot);
                if (value != first && value != second)
                    invalid.Enqueue(value);
            }
        });
        start.Set();
        await Task.WhenAll(writers.Append(reader));
        Assert.Empty(invalid);
    }

    [Fact]
    public void PointerSlotsRejectUnalignedForeignAndFreedMemory()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        using var other = new NativeMemory(environment.Platform, environment.Architecture);
        nint allocation = memory.Allocate(memory.PageSize);
        nint foreign = other.Allocate(memory.PageSize);
        Assert.Throws<ArgumentException>(() => memory.ExchangePointer(allocation + 1, (nint)1));
        Assert.Throws<ArgumentException>(() => memory.ReadPointer(allocation + 1));
        Assert.Throws<ArgumentException>(() => memory.ExchangePointer(foreign, (nint)1));
        Assert.Throws<ArgumentException>(() => memory.ReadPointer(foreign));
        memory.Free(allocation, memory.PageSize);
        Assert.Throws<ArgumentException>(() => memory.ExchangePointer(allocation, (nint)1));
        Assert.Throws<ArgumentException>(() => memory.ReadPointer(allocation));
    }

    [Fact]
    public void ExecutableRangesRejectUnalignedUnownedAndOutOfBoundsRequests()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        using var other = new NativeMemory(environment.Platform, environment.Architecture);
        nint allocation = memory.Allocate(checked(memory.PageSize * 2));
        nint foreign = other.Allocate(memory.PageSize);
        Assert.Throws<ArgumentException>(() => memory.SealExecutable(allocation + 1, 1));
        Assert.Throws<ArgumentException>(() => memory.SealExecutable(foreign, 1));
        Assert.Throws<ArgumentException>(() => memory.SealExecutable(allocation + memory.PageSize, memory.PageSize + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => memory.SealExecutable(allocation, 0));
        Assert.Equal(0, memory.ExchangePointer(allocation, (nint)42));
    }

    [Fact]
    public void ReadAvailableStopsBeforeAnUnreadablePage()
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint allocation = memory.Allocate(checked(memory.PageSize * 2));
        nint start = allocation + memory.PageSize - 4;
        byte[] expected = [1, 2, 3, 4];
        memory.Write(start, expected);
        SetNoAccess(allocation + memory.PageSize, memory.PageSize, environment.Platform);

        Assert.Equal(expected, memory.ReadAvailable(start, 64));
        Assert.Throws<InvalidOperationException>(() => memory.Read(start, 64));
        Assert.Throws<InvalidOperationException>(() => memory.ReadAvailable(allocation + memory.PageSize, 4));
    }

    [Fact]
    public void DisposedAllocatorRejectsPointerAccess()
    {
        var environment = RuntimeEnvironment.Detect();
        var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint allocation = memory.Allocate(memory.PageSize);
        memory.Dispose();
        Assert.Throws<ObjectDisposedException>(() => memory.ReadPointer(allocation));
        Assert.Throws<ObjectDisposedException>(() => memory.ExchangePointer(allocation, (nint)123));
        Assert.Throws<ObjectDisposedException>(() => memory.ReadAvailable(allocation, 1));
    }

    private static unsafe nint ReadPointerWithoutAllocatorLock(nint address) =>
        Volatile.Read(ref *(nint*)address);

    private static unsafe void SetNoAccess(nint address, int size, RuntimePlatform platform)
    {
        if (platform == RuntimePlatform.Windows)
        {
            if (!VirtualProtect(address, (nuint)size, 1, out _))
                throw new InvalidOperationException($"VirtualProtect failed: {Marshal.GetLastPInvokeError()}.");
            return;
        }
        string[] candidates = platform switch
        {
            RuntimePlatform.MacOS => ["/usr/lib/libSystem.B.dylib"],
            RuntimePlatform.Android => ["libc.so"],
            _ => ["libc.so.6", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1", "libc.musl-i386.so.1",
                "/lib/ld-musl-x86_64.so.1", "/lib/ld-musl-aarch64.so.1", "/lib/ld-musl-i386.so.1"],
        };
        foreach (string candidate in candidates)
        {
            if (!NativeLibrary.TryLoad(candidate, out nint library))
                continue;
            try
            {
                var protect = (delegate* unmanaged[Cdecl]<nint, nuint, int, int>)NativeLibrary.GetExport(library, "mprotect");
                if (protect(address, (nuint)size, 0) != 0)
                    throw new InvalidOperationException("mprotect(PROT_NONE) failed.");
                return;
            }
            finally { NativeLibrary.Free(library); }
        }
        throw new InvalidOperationException("Cannot locate the system memory-protection API for this test.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint oldProtection);
}
