using System.Runtime.InteropServices;

namespace SeamCore;

internal enum RuntimePlatform { Windows, Linux, Android, MacOS }
internal enum InstructionSet { X86, X64, Arm64 }

internal readonly record struct RuntimeEnvironment(RuntimePlatform Platform, InstructionSet Architecture)
{
    public static RuntimeEnvironment Detect()
    {
        var platform = OperatingSystem.IsWindows() ? RuntimePlatform.Windows
            : OperatingSystem.IsAndroid() ? RuntimePlatform.Android
            : OperatingSystem.IsMacOS() ? RuntimePlatform.MacOS
            : OperatingSystem.IsLinux() ? RuntimePlatform.Linux
            : throw new PlatformNotSupportedException("Supported systems: Windows, Android, Linux and macOS.");
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X86 => InstructionSet.X86,
            System.Runtime.InteropServices.Architecture.X64 => InstructionSet.X64,
            System.Runtime.InteropServices.Architecture.Arm64 => InstructionSet.Arm64,
            var value => throw new PlatformNotSupportedException($"Instruction set {value} is not supported. ARM32/Thumb is not ARM64.")
        };
        return new(platform, architecture);
    }

    public static RuntimeEnvironment Resolve(SeamOptions options)
    {
        var detected = Detect();
        var platform = options.Platform switch
        {
            SeamPlatform.Auto => detected.Platform,
            SeamPlatform.Windows => RuntimePlatform.Windows,
            SeamPlatform.Linux => RuntimePlatform.Linux,
            SeamPlatform.Android => RuntimePlatform.Android,
            SeamPlatform.MacOS => RuntimePlatform.MacOS,
            _ => throw new ArgumentOutOfRangeException(nameof(options.Platform))
        };
        var architecture = options.Architecture switch
        {
            SeamArchitecture.Auto => detected.Architecture,
            SeamArchitecture.X86 => InstructionSet.X86,
            SeamArchitecture.X64 => InstructionSet.X64,
            SeamArchitecture.Arm64 => InstructionSet.Arm64,
            _ => throw new ArgumentOutOfRangeException(nameof(options.Architecture))
        };
        // A manual choice selects the backend, not an emulator. Never execute foreign code.
        if (platform != detected.Platform || architecture != detected.Architecture)
            throw new PlatformNotSupportedException($"Requested {platform}/{architecture}, but this process runs {detected.Platform}/{detected.Architecture}. Cross-process and cross-architecture hooking are not supported.");
        return new(platform, architecture);
    }

    public SeamPlatform PublicPlatform => Platform switch
    {
        RuntimePlatform.Windows => SeamPlatform.Windows,
        RuntimePlatform.Linux => SeamPlatform.Linux,
        RuntimePlatform.Android => SeamPlatform.Android,
        _ => SeamPlatform.MacOS
    };

    public SeamArchitecture PublicArchitecture => Architecture switch
    {
        InstructionSet.X86 => SeamArchitecture.X86,
        InstructionSet.X64 => SeamArchitecture.X64,
        _ => SeamArchitecture.Arm64
    };
}
