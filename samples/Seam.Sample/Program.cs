using System.Reflection;
using System.Runtime.CompilerServices;

Console.WriteLine($"Platform: {Seam.CurrentPlatform}; architecture: {Seam.CurrentArchitecture}");
var method = typeof(Example).GetMethod(nameof(Example.Calculate))!;
using var coordinator = new SeamCooperativeCoordinator();
var options = new SeamOptions { PatchCoordinator = coordinator };

Func<int, int> original = null!;
Func<int, int> replacement = value => original!(value) + 100;
using (coordinator.EnterExecution())
    Console.WriteLine($"Before: {Example.Calculate(5)}");

var hook = Seam.PrepareManaged(method, replacement, out original, options);
try
{
    hook.Enable();
    using (coordinator.EnterExecution())
    {
        Console.WriteLine($"Hooked: {Example.Calculate(5)}");
        Console.WriteLine($"Original: {original(5)}");
    }

    hook.Disable();
    using (coordinator.EnterExecution())
        Console.WriteLine($"Disabled: {Example.Calculate(5)}");

    hook.Enable();
    hook.Dispose(); // Disable only; the entry relay and trampoline remain retained.
    using (coordinator.EnterExecution())
        Console.WriteLine($"Disposed: {Example.Calculate(5)}");

    using (hook.Quiesce()) { }
    hook.Release();
}
finally
{
    if (!hook.IsReleased)
        hook.Release();
}
using (coordinator.EnterExecution())
    Console.WriteLine($"Released: {Example.Calculate(5)}");

public static class Example
{
    // Install hooks before callers are JIT-compiled, or ensure the target cannot be inlined.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static int Calculate(int value)
    {
        int result = value * 2;
        for (int index = 0; index < 3; index++)
            result += index;
        return result;
    }
}
