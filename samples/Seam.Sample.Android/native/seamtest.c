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
