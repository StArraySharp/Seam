using System.Reflection;
using System.Runtime.InteropServices;
using SeamCore;
using Xunit;
using NativeMemory = SeamCore.NativeMemory;
using RuntimeEnvironment = SeamCore.RuntimeEnvironment;

namespace SeamTests;

public sealed class CallingConventionTests
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CdeclUnary(int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StdCallUnary(int value);

    [UnmanagedFunctionPointer(CallingConvention.FastCall)]
    private delegate int FastCallUnary(int value);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate int ThisCallUnary(int value);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int WinapiUnary(int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StdCallBinary(int a, int b);

    [Fact]
    public void CdeclRoundTrip()
    {
        CdeclUnary replacement = value => value * 3;
        RoundTrip(typeof(CdeclUnary), UnaryCode(CallingConvention.Cdecl), replacement, 6, 15, 5);
    }

    [Fact]
    public void WindowsStdCallRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
            return;
        StdCallUnary replacement = value => value * 3;
        RoundTrip(typeof(StdCallUnary), UnaryCode(CallingConvention.StdCall), replacement, 6, 15, 5);
    }

    [Fact]
    public void FastCallIsRejectedByClr()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        nint address = memory.Allocate(4096);
        var error = Assert.Throws<TypeLoadException>(
            () => Marshal.GetDelegateForFunctionPointer(address, typeof(FastCallUnary)));
        Assert.Contains("calling convention", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WindowsThisCallRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
            return;
        ThisCallUnary replacement = value => value * 3;
        RoundTrip(typeof(ThisCallUnary), UnaryCode(CallingConvention.ThisCall), replacement, 6, 15, 5);
    }

    [Fact]
    public void WindowsWinapiRoundTrip()
    {
        if (!OperatingSystem.IsWindows())
            return;
        WinapiUnary replacement = value => value * 3;
        RoundTrip(typeof(WinapiUnary), UnaryCode(CallingConvention.Winapi), replacement, 6, 15, 5);
    }

    [Fact]
    public void WindowsStdCallPassesTwoStackArguments()
    {
        if (!OperatingSystem.IsWindows())
            return;
        StdCallBinary replacement = (a, b) => a * 10 + b;
        RoundTrip(typeof(StdCallBinary), BinaryCode(CallingConvention.StdCall), replacement, 7, 43, 4, 3);
    }

    private static void RoundTrip(Type delegateType, byte[] code, Delegate replacement,
        int baseline, int hooked, params object[] arguments)
    {
        var environment = RuntimeEnvironment.Detect();
        using var memory = new NativeMemory(environment.Platform, environment.Architecture);
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };
        nint address = memory.Allocate(4096);
        memory.Write(address, code);
        memory.SealExecutable(address, 4096);

        var target = Marshal.GetDelegateForFunctionPointer(address, delegateType);
        using (coordinator.EnterExecution())
            Assert.Equal(baseline, (int)target.DynamicInvoke(arguments)!);

        var hook = Seam.HookUnManaged(address, replacement, out nint originalAddress, options);
        try
        {
            var original = Marshal.GetDelegateForFunctionPointer(originalAddress, delegateType);
            using (coordinator.EnterExecution())
                Assert.Equal(baseline, (int)original.DynamicInvoke(arguments)!);
            using (coordinator.EnterExecution())
                Assert.Equal(hooked, (int)target.DynamicInvoke(arguments)!);
        }
        finally
        {
            hook.Release();
        }

        using (coordinator.EnterExecution())
            Assert.Equal(baseline, (int)target.DynamicInvoke(arguments)!);
    }

    private static byte[] UnaryCode(CallingConvention convention)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return Compose([0x00, 0x04, 0x00, 0x11], [0xC0, 0x03, 0x5F, 0xD6], 16, Arm64Nop); // add w0,w0,#1; ret

        if (IntPtr.Size == 8)
        {
            byte baseRegister = OperatingSystem.IsWindows() ? (byte)0x41 : (byte)0x47; // rcx vs SysV rdi
            return Compose([0x8D, baseRegister, 0x01], [0xC3], 14, [0x90]);
        }

        return convention switch
        {
            CallingConvention.StdCall =>
                Compose([0x8B, 0x44, 0x24, 0x04, 0x83, 0xC0, 0x01], [0xC2, 0x04, 0x00], 5, [0x90]), // ret 4
            CallingConvention.FastCall or CallingConvention.ThisCall =>
                Compose([0x8D, 0x41, 0x01], [0xC3], 5, [0x90]), // arg in ecx
            _ =>
                Compose([0x8B, 0x44, 0x24, 0x04, 0x83, 0xC0, 0x01], [0xC3], 5, [0x90]),
        };
    }

    private static byte[] BinaryCode(CallingConvention convention)
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return Compose([0x00, 0x00, 0x01, 0x0B], [0xC0, 0x03, 0x5F, 0xD6], 16, Arm64Nop); // add w0,w0,w1; ret

        if (IntPtr.Size == 8)
            return Compose([0x8D, 0x04, 0x11], [0xC3], 14, [0x90]); // lea eax,[rcx+rdx]; ret

        return convention == CallingConvention.StdCall
            ? Compose([0x8B, 0x44, 0x24, 0x04, 0x8B, 0x4C, 0x24, 0x08, 0x03, 0xC1], [0xC2, 0x08, 0x00], 5, [0x90]) // ret 8
            : Compose([0x8B, 0x44, 0x24, 0x04, 0x8B, 0x4C, 0x24, 0x08, 0x03, 0xC1], [0xC3], 5, [0x90]);
    }

    private static readonly byte[] Arm64Nop = [0x1F, 0x20, 0x03, 0xD5];

    // The entry overwrite must fit in whole instructions before the function's ret,
    // so pad the prologue (never the return) up to the architecture's jump size.
    private static byte[] Compose(byte[] body, byte[] ret, int minimumBytes, byte[] nop)
    {
        int padding = minimumBytes - body.Length;
        if (padding < 0)
            padding = 0;
        if (padding % nop.Length != 0)
            padding += nop.Length - padding % nop.Length;

        var code = new List<byte>(padding + body.Length + ret.Length);
        for (int offset = 0; offset < padding; offset += nop.Length)
            code.AddRange(nop);
        code.AddRange(body);
        code.AddRange(ret);
        return [.. code];
    }
}
