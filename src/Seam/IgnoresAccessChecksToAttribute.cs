namespace System.Runtime.CompilerServices;

// CoreCLR recognizes this by its full name. It allows a generated forwarder to
// call user-defined private delegate/signature types without a native helper.
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
{
    public string AssemblyName { get; } = assemblyName;
}
