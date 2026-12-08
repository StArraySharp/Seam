// Tiny ARM64 library used by Seam.SampleAndroid to validate native detours on device.
// Kept intentionally small: the prologue must be long enough for an entry patch.

static volatile int seam_bias = 7;

__attribute__((noinline, visibility("default")))
int seam_test_add(int value)
{
    int result = value;
    for (int index = 0; index < 2; index++)
        result += seam_bias;
    return result;
}

// Ten arguments: integers use x0-x7 with the rest on the stack, and the double
// arrives in d0, so the detour has to preserve general, FP and stack arguments.
__attribute__((noinline, visibility("default")))
long seam_test_mix(int a, long b, double c, int d, int e, int f, int g, int h, int i, long j)
{
    double scaled = c * 2.0;
    long sum = (long)scaled + a + b + d + e + f + g + h + i + j;
    return sum + seam_bias;
}
