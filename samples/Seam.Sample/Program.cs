using System.Reflection;
using System.Runtime.CompilerServices;

Console.WriteLine($"Platform: {Seam.CurrentPlatform}; architecture: {Seam.CurrentArchitecture}");
var method = typeof(Example).GetMethod(nameof(Example.Calculate))!;
Console.WriteLine($"Before: {Example.Calculate(5)}");

Func<int, int> original = null!;
Func<int, int> replacement = value => original!(value) + 100;
using (var hook = Seam.HookManaged(method, replacement, out original))
{
    Console.WriteLine($"Hooked: {Example.Calculate(5)}");
    Console.WriteLine($"Original: {original(5)}");
}
Console.WriteLine($"Restored: {Example.Calculate(5)}");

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
