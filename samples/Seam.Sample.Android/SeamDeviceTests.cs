using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Android.Util;

namespace SeamSampleAndroid;

internal static class SeamDeviceTests
{
    private const string Tag = "SeamDevice";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeUnary(int value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeAtoi([MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long NativeMix(int a, long b, double c, int d, int e, int f, int g, int h, int i, long j);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long NativeStrtol([MarshalAs(UnmanagedType.LPUTF8Str)] string text, nint endPointer, int radix);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeCdecl(int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NativeStdCall(int value);

    [UnmanagedFunctionPointer(CallingConvention.FastCall)]
    private delegate int NativeFastCall(int value);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate int NativeThisCall(int self);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int NativeWinapi(int value);

    private static readonly StringBuilder Report = new();
    private static int _passed;
    private static int _failed;

    public static string Run()
    {
        lock (Report)
        {
            Report.Clear();
            _passed = 0;
            _failed = 0;

            WriteEnvironment();

            Run("Native .so detour (libseamtest.so)", NativeLibraryDetour);
            Run("Native .so detour (10 args, mixed types)", NativeMultiArgumentDetour);
            Run("Native libc detour (atoi, 1 arg)", LibcDetour);
            Run("Native libc detour (strtol, 3 args)", LibcStrtolDetour);
            Run("Managed static detour (CoreCLR JIT)", ManagedDetour);

            CallingConventions();

            Diagnostics();

            Report.AppendLine();
            Report.AppendLine($"Summary: {_passed} passed, {_failed} failed");
            Report.AppendLine(_failed == 0 ? "RESULT: PASS" : "RESULT: FAIL");

            var text = Report.ToString();
            Log.Info(Tag, text);
            return text;
        }
    }

    private static void WriteEnvironment()
    {
        Line("Seam · Android device validation");
        Line($"Time      : {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Line($"Device    : {Android.OS.Build.Manufacturer} {Android.OS.Build.Model}, Android {Android.OS.Build.VERSION.Release} (API {(int)Android.OS.Build.VERSION.SdkInt})");
        Line($"Framework : {RuntimeInformation.FrameworkDescription}");
        Line($"Arch      : {RuntimeInformation.ProcessArchitecture}");
        Line($"Runtime   : {(Type.GetType("Mono.Runtime") is null ? "CoreCLR" : "Mono")}");
        Line($"Seam      : {(global::Seam.CurrentPlatform)} / {(global::Seam.CurrentArchitecture)}");
        Line($"Page size : {Environment.SystemPageSize} bytes");
        Line("");
    }

    private static void Run(string name, Action test)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            test();
            _passed++;
            Line($"PASS  {name}  ({watch.ElapsedMilliseconds} ms)");
        }
        catch (Exception error)
        {
            _failed++;
            Line($"FAIL  {name}  ({watch.ElapsedMilliseconds} ms)");
            Line($"      {error.GetType().Name}: {error.Message}");
            if (error.Message.Contains("Arm64 branch range", StringComparison.Ordinal))
            {
                Line("      NOTE  CoreCLR reserves the address space around JIT code; no trampoline");
                Line("            can be mapped within the ±128 MB ARM64 branch range.");
            }
            Log.Error(Tag, $"{name} failed: {error}");
        }
    }

    private static void NativeLibraryDetour()
    {
        nint library = NativeLibrary.Load("libseamtest.so");
        try
        {
            nint address = NativeLibrary.GetExport(library, "seam_test_add");
            var target = Marshal.GetDelegateForFunctionPointer<NativeUnary>(address);
            Require(target(5) == 19, "baseline native call"); // 5 + 7 + 7

            using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
            var options = new SeamOptions { PatchCoordinator = coordinator };
            NativeUnary? original = null;
            int calls = 0;
            NativeUnary replacement = value =>
            {
                calls++;
                return original!(value) * 3;
            };

            var hook = global::Seam.HookUnManaged(address, replacement, out nint originalAddress, options);
            try
            {
                original = hook.GetOriginal<NativeUnary>();
                Require(originalAddress == hook.OriginalAddress, "original address mismatch");
                Require(original(5) == 19, "original trampoline returned the wrong value");

                using (coordinator.EnterExecution())
                    Require(target(5) == 57, "replacement not active");
                Require(calls == 1, "replacement was not invoked exactly once");

                GC.Collect();
                GC.WaitForPendingFinalizers();
                using (coordinator.EnterExecution())
                    Require(target(6) == 60, "hook lost after GC");
            }
            finally
            {
                hook.Release();
            }

            using (coordinator.EnterExecution())
                Require(target(5) == 19, "Release did not restore the native entry");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static void NativeMultiArgumentDetour()
    {
        nint library = NativeLibrary.Load("libseamtest.so");
        try
        {
            nint address = NativeLibrary.GetExport(library, "seam_test_mix");
            var target = Marshal.GetDelegateForFunctionPointer<NativeMix>(address);
            // 3.0 * 2 + 1 + 2 + 4 + 5 + 6 + 7 + 8 + 9 + 10 + bias(7) = 65
            Require(target(1, 2, 3.0, 4, 5, 6, 7, 8, 9, 10) == 65, "baseline multi-argument call");

            using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
            var options = new SeamOptions { PatchCoordinator = coordinator };
            NativeMix? original = null;
            NativeMix replacement = (a, b, c, d, e, f, g, h, i, j) =>
                original!(a, b, c, d, e, f, g, h, i, j) + 1000;

            var hook = global::Seam.HookUnManaged(address, replacement, out _, options);
            try
            {
                original = hook.GetOriginal<NativeMix>();
                Require(original(1, 2, 3.0, 4, 5, 6, 7, 8, 9, 10) == 65,
                    "original multi-argument call");

                using (coordinator.EnterExecution())
                    Require(target(1, 2, 3.0, 4, 5, 6, 7, 8, 9, 10) == 1065,
                        "replacement did not preserve general/FP/stack arguments");

                GC.Collect();
                GC.WaitForPendingFinalizers();
                // 4.0 * 2 + 2 + 3 + 5 + 6 + 7 + 8 + 9 + 10 + 11 + bias(7) = 76
                using (coordinator.EnterExecution())
                    Require(target(2, 3, 4.0, 5, 6, 7, 8, 9, 10, 11) == 1076,
                        "hook lost after GC");
            }
            finally
            {
                hook.Release();
            }

            using (coordinator.EnterExecution())
                Require(target(1, 2, 3.0, 4, 5, 6, 7, 8, 9, 10) == 65,
                    "Release did not restore the native entry");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static void LibcDetour()
    {
        nint library = NativeLibrary.Load("libc.so");
        try
        {
            nint address = NativeLibrary.GetExport(library, "atoi");
            var target = Marshal.GetDelegateForFunctionPointer<NativeAtoi>(address);
            Require(target("123") == 123, "baseline atoi call");

            using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
            var options = new SeamOptions { PatchCoordinator = coordinator };
            NativeAtoi? original = null;
            NativeAtoi replacement = text => original!(text) * 3;

            var hook = global::Seam.HookUnManaged(address, replacement, out _, options);
            try
            {
                original = hook.GetOriginal<NativeAtoi>();
                Require(original("7") == 7, "original atoi returned the wrong value");
                using (coordinator.EnterExecution())
                    Require(target("7") == 21, "replacement not active");
            }
            finally
            {
                hook.Release();
            }

            using (coordinator.EnterExecution())
                Require(target("7") == 7, "Release did not restore libc atoi");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static void LibcStrtolDetour()
    {
        nint library = NativeLibrary.Load("libc.so");
        try
        {
            nint address = NativeLibrary.GetExport(library, "strtol");
            var target = Marshal.GetDelegateForFunctionPointer<NativeStrtol>(address);
            Require(target("123", 0, 10) == 123, "baseline strtol call");

            using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
            var options = new SeamOptions { PatchCoordinator = coordinator };
            NativeStrtol? original = null;
            NativeStrtol replacement = (text, endPointer, radix) =>
                original!(text, endPointer, radix) * 2;

            var hook = global::Seam.HookUnManaged(address, replacement, out _, options);
            try
            {
                original = hook.GetOriginal<NativeStrtol>();
                Require(original("7", 0, 10) == 7, "original strtol returned the wrong value");
                using (coordinator.EnterExecution())
                    Require(target("21", 0, 10) == 42, "replacement not active");
            }
            finally
            {
                hook.Release();
            }

            using (coordinator.EnterExecution())
                Require(target("21", 0, 10) == 21, "Release did not restore libc strtol");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static void ManagedDetour()
    {
        var method = typeof(ManagedTargets).GetMethod(nameof(ManagedTargets.Calculate))!;
        using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
        var options = new SeamOptions { PatchCoordinator = coordinator };

        using (coordinator.EnterExecution())
            Require(ManagedTargets.Calculate(5) == 13, "baseline call");

        Func<int, int> original = null!;
        Func<int, int> replacement = value => original!(value) + 100;
        var hook = global::Seam.HookManaged(method, replacement, out original, options);
        try
        {
            using (coordinator.EnterExecution())
                Require(ManagedTargets.Calculate(5) == 113, "replacement not active");

            Require(original(5) == 13, "original delegate did not reach the trampoline");

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using (coordinator.EnterExecution())
                Require(ManagedTargets.Calculate(5) == 113, "hook lost after GC");

            hook.Disable();
            using (coordinator.EnterExecution())
                Require(ManagedTargets.Calculate(5) == 13, "Disable did not restore the entry");

            hook.Enable();
            using (coordinator.EnterExecution())
                Require(ManagedTargets.Calculate(5) == 113, "Enable did not reinstall the entry");
        }
        finally
        {
            hook.Release();
        }

        using (coordinator.EnterExecution())
            Require(ManagedTargets.Calculate(5) == 13, "Release did not restore the entry");
    }

    private static void CallingConventions()
    {
        Line("");
        Line("Calling conventions (ARM64 has a single AAPCS64 ABI)");
        nint library = NativeLibrary.Load("libseamtest.so");
        try
        {
            nint address = NativeLibrary.GetExport(library, "seam_test_add");
            ConventionProbe("Cdecl", address,
                () => Marshal.GetDelegateForFunctionPointer<NativeCdecl>(address),
                () => (NativeCdecl)(value => 999));
            ConventionProbe("StdCall", address,
                () => Marshal.GetDelegateForFunctionPointer<NativeStdCall>(address),
                () => (NativeStdCall)(value => 999));
            ConventionProbe("FastCall", address,
                () => Marshal.GetDelegateForFunctionPointer<NativeFastCall>(address),
                () => (NativeFastCall)(value => 999));
            ConventionProbe("ThisCall", address,
                () => Marshal.GetDelegateForFunctionPointer<NativeThisCall>(address),
                () => (NativeThisCall)(value => 999));
            ConventionProbe("Winapi", address,
                () => Marshal.GetDelegateForFunctionPointer<NativeWinapi>(address),
                () => (NativeWinapi)(value => 999));
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static void ConventionProbe(string name, nint address,
        Func<Delegate> targetFactory, Func<Delegate> replacementFactory)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var target = targetFactory();
            var replacement = replacementFactory();
            Require(Call(target, 5) == 19, "baseline call");

            using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(5));
            var options = new SeamOptions { PatchCoordinator = coordinator };
            var hook = global::Seam.HookUnManaged(address, replacement, out _, options);
            try
            {
                var original = Marshal.GetDelegateForFunctionPointer(hook.OriginalAddress, target.GetType());
                using (coordinator.EnterExecution())
                    Require(Call(target, 5) == 999, "replacement not active");
                Require(Call(original, 5) == 19, "original trampoline returned the wrong value");
            }
            finally
            {
                hook.Release();
            }

            using (coordinator.EnterExecution())
                Require(Call(target, 5) == 19, "Release did not restore the entry");
            Line($"PASS  {name}  ({watch.ElapsedMilliseconds} ms, aliased to AAPCS64)");
        }
        catch (Exception error)
        {
            Line($"INFO  {name}  ({watch.ElapsedMilliseconds} ms): {error.GetType().Name}: {error.Message}");
        }
    }

    private static int Call(Delegate function, int value)
    {
        return (int)function.DynamicInvoke(value)!;
    }

    private static void Diagnostics()
    {
        Line("");
        Line("Diagnostics (address space within the ARM64 ±128 MB branch range)");

        var jit = typeof(ManagedTargets).GetMethod(nameof(ManagedTargets.Calculate))!;
        RuntimeHelpers.PrepareMethod(jit.MethodHandle);
        Line($"  JIT target 0x{jit.MethodHandle.GetFunctionPointer():X}");
        Line($"    {DescribeWindow(jit.MethodHandle.GetFunctionPointer())}");

        nint libc = NativeLibrary.Load("libc.so");
        try
        {
            nint atoi = NativeLibrary.GetExport(libc, "atoi");
            Line($"  libc atoi  0x{atoi:X}");
            Line($"    {DescribeWindow(atoi)}");
        }
        finally
        {
            NativeLibrary.Free(libc);
        }
    }

    private static string DescribeWindow(nint address)
    {
        const ulong window = 128UL * 1024 * 1024;
        ulong center = (ulong)address;
        ulong begin = center - window;
        ulong end = center + window;
        var ranges = new List<(ulong Start, ulong End)>();
        try
        {
            foreach (var line in File.ReadLines("/proc/self/maps"))
            {
                int dash = line.IndexOf('-');
                int space = dash < 0 ? -1 : line.IndexOf(' ', dash);
                if (dash < 0 || space < 0)
                    continue;
                if (!ulong.TryParse(line[..dash], System.Globalization.NumberStyles.HexNumber, null, out ulong start) ||
                    !ulong.TryParse(line[(dash + 1)..space], System.Globalization.NumberStyles.HexNumber, null, out ulong stop))
                    continue;
                if (stop <= begin || start >= end)
                    continue;
                ranges.Add((Math.Max(start, begin), Math.Min(stop, end)));
            }
        }
        catch (Exception error)
        {
            return error.Message;
        }

        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        ulong cursor = begin;
        ulong mapped = 0;
        ulong largestGap = 0;
        int largeGaps = 0;
        foreach (var range in ranges)
        {
            if (range.Start > cursor)
            {
                ulong gap = range.Start - cursor;
                if (gap >= 8192)
                {
                    largeGaps++;
                    largestGap = Math.Max(largestGap, gap);
                }
            }
            ulong start = Math.Max(cursor, range.Start);
            if (range.End > start)
            {
                mapped += range.End - start;
                cursor = range.End;
            }
        }
        if (end > cursor)
        {
            ulong gap = end - cursor;
            if (gap >= 8192)
            {
                largeGaps++;
                largestGap = Math.Max(largestGap, gap);
            }
        }

        return $"{mapped / 1024 / 1024} of {window * 2 / 1024 / 1024} MB mapped, " +
               $"{ranges.Count} mappings, gaps >= 8 KB: {largeGaps}, largest gap {largestGap / 1024} KB";
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Line(string text)
    {
        Report.AppendLine(text);
    }
}

internal static class ManagedTargets
{
    // The target must not be inlined into the test caller before the entry is patched.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static int Calculate(int value)
    {
        int result = value * 2;
        for (int index = 0; index < 3; index++)
            result += index;
        return result;
    }
}
