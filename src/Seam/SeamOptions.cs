/// <summary>Operating system used for executable memory and page protection.</summary>
public enum SeamPlatform
{
    Auto,
    Windows,
    Android,
    Linux,
    MacOS
}

/// <summary>The instruction set of the current process, independent of the host OS bitness.</summary>
public enum SeamArchitecture
{
    Auto,
    X86,
    X64,
    Arm64
}

/// <summary>Settings captured when a hook is installed.</summary>
public sealed record SeamOptions
{
    public SeamPlatform Platform { get; init; } = SeamPlatform.Auto;
    public SeamArchitecture Architecture { get; init; } = SeamArchitecture.Auto;
    public ISeamPatchCoordinator? PatchCoordinator { get; init; }

    /// <summary>
    /// Opts into managed hooks when CoreCLR tiered compilation has not been disabled.
    /// ReJIT, tier promotion and hot reload can replace patched code. Default: false.
    /// </summary>
    public bool AllowTieredCompilation { get; init; }
}
