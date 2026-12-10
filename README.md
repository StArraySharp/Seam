# Seam

.NET 10 函数 Hook 类库。库和指令重定位逻辑均使用 C#；x86/x64 解码使用纯托管的 [Iced 1.21.0](https://github.com/icedland/iced)。不需要编译或分发额外的 C/C++ 动态库，页保护、内存映射和指令缓存操作通过 P/Invoke 调用操作系统。

```csharp
SeamHook PrepareManaged(MethodInfo method, Delegate replace, out Delegate orig,
    SeamOptions? options = null);

SeamHook PrepareManaged<TDelegate>(MethodInfo method, TDelegate replace,
    out TDelegate orig, SeamOptions? options = null) where TDelegate : Delegate;

SeamHook PrepareUnManaged(nint method, Delegate replace, out nint orig,
    SeamOptions? options = null);

SeamHook HookManaged(MethodInfo method, Delegate replace, out Delegate orig,
    SeamOptions? options = null);
SeamHook HookManaged<TDelegate>(MethodInfo method, TDelegate replace,
    out TDelegate orig, SeamOptions? options = null) where TDelegate : Delegate;
SeamHook HookUnManaged(nint method, Delegate replace, out nint orig,
    SeamOptions? options = null);

void SeamHook.Enable(ISeamPatchCoordinator? coordinator = null);
void SeamHook.Disable();
IDisposable SeamHook.Quiesce(ISeamPatchCoordinator? coordinator = null);
void SeamHook.Release(ISeamPatchCoordinator? coordinator = null);
void SeamHook.Dispose(); // 仅禁用路由，不恢复入口或释放资源
```

`HookManaged` / `HookUnManaged` 是 Prepare 加首次 `Enable()` 的便利重载；它们同样需要提供配置好的协调器。需要先发布回调依赖时，使用 `Prepare...` 和 `Enable()` 分开操作。

## 使用

NuGet 包 ID 为 `StArray.Seam`（NuGet 上的 `Seam` 属于另一个项目），程序集名和 API 仍为 `Seam`。

```bash
dotnet add package StArray.Seam --version 1.0.0
```

也可以将 `Seam.csproj` 作为项目引用。源码仓库：[StArraySharp/Seam](https://github.com/StArraySharp/Seam)。使用托管 Hook 的**可执行项目**需要禁用分层编译：

```xml
<PropertyGroup>
  <TieredCompilation>false</TieredCompilation>
</PropertyGroup>
```

也可以在进程启动前设置 `DOTNET_TieredCompilation=0`。库不能在进程启动后可靠地关闭 JIT 分层编译，默认会检查该配置。若明确接受 tier promotion/ReJIT 导致 Hook 失效，可以设置 `AllowTieredCompilation = true`。

托管静态方法，包含调用原函数的闭包：

```csharp
using System.Reflection;
using System.Runtime.CompilerServices;

using var coordinator = new SeamCooperativeCoordinator();
var options = new SeamOptions { PatchCoordinator = coordinator };

Func<int, int> original = null!;
Func<int, int> replacement = value => original(value) + 100;
MethodInfo method = typeof(Target).GetMethod(nameof(Target.Calculate))!;

// Prepare 不修改目标入口，因此可以先保存 original 和其他回调状态。
var hook = Seam.PrepareManaged(method, replacement, out original, options);
try
{
    hook.Enable();
    using (coordinator.EnterExecution())
    {
        Console.WriteLine(Target.Calculate(5)); // 110
        Console.WriteLine(original(5));         // 10
    }

    hook.Disable(); // 原子切回 original；已开始的 replacement 仍可能在运行。
    using (coordinator.EnterExecution())
        Console.WriteLine(Target.Calculate(5)); // 10

    // 排空所有登记调用。生产宿主还必须阻止新的外部调用源。
    using (hook.Quiesce()) { }
    hook.Release(); // 恢复入口并释放常驻 relay/trampoline。
}
finally
{
    if (!hook.IsReleased)
        hook.Release();
}

public static class Target
{
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static int Calculate(int value)
    {
        int result = value;
        for (int index = 0; index < 5; index++) result++;
        return result;
    }
}
```

对于引用类型实例方法，替换委托必须显式接收第一个 `this` 参数。例如 `int Player.GetScore(int bonus)` 对应 `Func<Player, int, int>`。替换返回类型、参数类型和 `ref/out` 必须与目标严格一致。非泛型的具名委托也可以使用。

非托管函数需声明与原函数一致的 ABI；下面片段中的 `functionAddress` 是调用方取得的有效函数入口：

```csharp
using System.Runtime.InteropServices;

NativeFunction replacement = value => value + 100;
using var coordinator = new SeamCooperativeCoordinator();
var options = new SeamOptions { PatchCoordinator = coordinator };
var hook = Seam.PrepareUnManaged(functionAddress, replacement, out nint originalAddress, options);
NativeFunction original = hook.GetOriginal<NativeFunction>();
hook.Enable();
using (coordinator.EnterExecution())
{
    Console.WriteLine(Marshal.GetDelegateForFunctionPointer<NativeFunction>(functionAddress)(5));
    Console.WriteLine(original(5));
}
hook.Disable();
using (hook.Quiesce()) { }
hook.Release();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
delegate int NativeFunction(int value);
```

委托类型需要 `using System.Runtime.InteropServices;`。不要将 `Func<>`/`Action<>` 用于非托管入口；使用标有 `UnmanagedFunctionPointer` 的非泛型具名委托。调用方负责参数宽度、结构体布局、字符编码和调用约定，异常不能穿过非托管边界。

## 平台与架构

默认依据当前**进程**自动识别平台和指令集。可以全局配置，也可以在每次安装时传入独立选项：

```csharp
Console.WriteLine(Seam.CurrentPlatform);
Console.WriteLine(Seam.CurrentArchitecture);

Seam.Configure(new SeamOptions
{
    Platform = SeamPlatform.Windows,
    Architecture = SeamArchitecture.X64
});

// 恢复自动检测：
Seam.Configure(new SeamOptions());
```

手动选择必须与实际进程一致。例如，Windows ARM64 上的 x64 进程应选择 X64。库会拒绝与当前进程不匹配的选项；不提供跨进程 Hook 或指令集模拟。

| 系统后端 | 指令集范围 | 内存操作 |
| --- | --- | --- |
| Windows | x86 / x64 / ARM64 | VirtualAlloc / VirtualProtect / FlushInstructionCache |
| Linux glibc、musl | x86 / x64 / ARM64 | mmap / mprotect；ARM64 缓存同步代码 |
| Android | x86 / x64 / ARM64 | libc mmap / mprotect；ARM64 缓存同步代码 |
| macOS | x64 / ARM64 | mmap / Mach 页信息 / sys_icache_invalidate |

以上为实现范围，运行时本身仍须支持所选系统/架构。**已在 Windows x64、Windows x86（完整测试套件 121 项）和 WSL Ubuntu 24.04 Linux x64、.NET 10.0.14 上实际执行测试；Android 12 ARM64（.NET 11 CoreCLR）真机已验证原生 detour（含多参数、混合类型与栈传参）与 libc detour，托管 detour 因 CoreCLR 代码堆占满 ±128 MB 分配窗口未通过（详见 [samples/Seam.Sample.Android](samples/Seam.Sample.Android/README.md)）；macOS、musl Linux 和 ARM64 的其他组合实际执行尚未验证。** ARM64 与 x86/x64 指令迁移另有不依赖目标 CPU 执行的测试向量。

## 生命周期与调用条件

- `PrepareManaged` / `PrepareUnManaged` 创建已准备但未安装入口的 `SeamHook`，可提前取得 original 并发布 dispatcher 状态。先发布所有回调依赖，再调用 `Enable()`。
- 首次 `Enable()` 修改入口前需要 `SeamOptions.PatchCoordinator`。默认没有协调器，因而可以 Prepare，但首次 Enable、`Quiesce()` 和 `Release()` 会明确失败。`HookManaged` / `HookUnManaged` 是 Prepare 加 Enable 的便利方法，必须传入配置了协调器的选项。
- 使用 `SeamCooperativeCoordinator` 时，每个可能调用目标、relay 或 original trampoline 的路径都必须在同一个协调器上包围 `EnterExecution()`。没有登记的原生、图形驱动或系统线程不受保护；此类宿主必须提供真正覆盖这些线程的 `ISeamPatchCoordinator`。
- 安装后的 `Enable()` / `Disable()` 只通过原子路由槽切换 replacement/original，不再改写入口机器码。`Disable()` 不等待已选取 replacement 的既有调用退出，不可据此立刻释放 replacement 的业务状态。
- `Dispose()` 等同 `Disable()`：只切回 original，保留 prepared/已安装入口、relay、trampoline、委托及注册表项，可再次 Enable。它不恢复原入口，也不释放常驻资源。
- `Quiesce()` 先 Disable，再取得协调器排他 scope。其返回的 `IDisposable` 在释放前阻止新的已登记执行，并等待现有已登记执行退出；必须在同一线程释放，不能跨 `await`。离开 Quiesce 后如需 Release，宿主还须继续阻止新的外部调用。
- `Release()` 需要协调器排他 scope，恢复原入口并释放 relay/trampoline。成功后 `orig`、`OriginalAddress` 和 `GetOriginal<TDelegate>()` 返回的入口全部失效。
- 活跃注册表持有 Hook 相关委托和目标方法，`ActiveHookCount` 只统计已安装入口，`RetainedHookCount` 还包括 prepared 和 disabled 句柄。保存句柄并显式 Release，避免进程生命周期内无意累积保留项。
- 入口修改仍是多字节写入。协调器必须覆盖所有可能执行目标、relay 或 trampoline 的线程；普通互斥锁、业务 dispatcher 的回调计数或仅停托管线程均不能证明原生入口安全。
- 同一入口或重叠入口不允许重复安装。其他工具修改已安装的入口后，本库拒绝卸载以避免覆盖对方的补丁。
- 分配 trampoline 时先写 RW 内存再设为 RX；修改现有页后恢复每段页的原保护，并刷新指令缓存。若安装失败会尝试回滚；回滚也失败时保留仍可能被引用的内存和委托，并抛出聚合异常。

## 支持边界

- **托管 Hook 需要 JIT 和 Reflection.Emit。** NativeAOT、Mono full-AOT 和 Android 的 AOT-only 托管方法不能使用 `HookManaged`。.NET 11 Android 使用 CoreCLR；实测其 JIT 代码堆预留会占满目标地址 ±128 MB 范围，`HookManaged` 目前无法分配 trampoline，原生 `HookUnManaged` 不受影响（见 [samples/Seam.Sample.Android](samples/Seam.Sample.Android/README.md)）。
- 已经内联到调用者的方法不会被入口 Hook 拦截。建议目标使用 `NoInlining`，并在调用者编译之前安装。`NoOptimization` 可让演示方法保留较长序言，但不能代替 `NoInlining`。
- 只支持非泛型托管方法。拒绝泛型方法、泛型声明类型、值类型实例方法、实例方法按值返回结构体、P/Invoke、`UnmanagedCallersOnly`、runtime/internal-call、synchronized 和 varargs 方法。虚方法 Hook 针对所选实现体；派生类重写有独立入口。
- 不接入 profiler/ReJIT，也不跟踪 Hot Reload 和运行时代码版本替换。ReadyToRun、特殊 runtime thunk、混淆壳以及版本变化后的入口需独立验证。
- trampoline 没有注册操作系统 unwind 信息或 CoreCLR GC 信息。托管被迁移序言中如果包含函数调用会拒绝安装。不要在 trampoline 执行期间依赖异常展开、异步栈遍历或平台原生异常传播；任意函数序言并非都能安全迁移。
- x86 需要至少 5 字节完整指令；x64 需要 14 字节；ARM64 需要 16 字节（以 PACIASP/PACIBSP 隐式 landing pad 开头时，需要 20 字节以保留 BTI 语义）。遇到过短函数、无法迁移的 PC 相关序列或提前终止的序言会明确拒绝。指令解码不能代替符号提供的完整函数长度证明，调用方必须传入真实入口。
- x64 trampoline 必须位于目标 ±2 GiB 内，ARM64 必须位于 ±128 MiB 内；地址空间不足会失败。ARM64 远距离 SIMD/零寄存器/预取 literal 若无法在 ±1 MiB 内保持寻址，会拒绝。
- 非托管替换的调用约定由委托类型上的 `UnmanagedFunctionPointerAttribute` 决定。Windows x86 已验证 Cdecl、StdCall、ThisCall、Winapi 及栈参数传递；x64/ARM64 只有单一平台 ABI，StdCall/ThisCall/Winapi 会被运行时视为别名。`CallingConvention.FastCall` 不被 .NET CoreCLR 支持，`Marshal.GetDelegateForFunctionPointer` 会抛出 `TypeLoadException`。Seam 无法校验声明的约定是否与真实目标一致，错误匹配在 x86 上会破坏调用栈。
- 保留入口 ENDBR/BTI，并为 trampoline 添加相应 landing pad。**不承诺完整的 CET/CFG/BTI 策略兼容性**；替换入口和宿主仍需满足系统控制流策略。
- ARM64 支持普通 ARMv8-A A64 序言，传统 PACIASP/AUTIASP 仅限 PACM=0。不支持 arm64e 签名函数指针认证、依赖 PC 的新 PAC 指令或完整 SME 指令集。
- macOS Hardened Runtime、代码签名和 MAP_JIT 策略、Android SELinux 或禁用动态代码的进程可能拒绝写代码或建立 RX 映射。后端会抛出异常，不会绕过系统策略。

## 构建与验证

```bash
dotnet build Seam.slnx
dotnet test tests/Seam.Tests/Seam.Tests.csproj
dotnet test tests/Seam.Tests/Seam.Tests.csproj -a x86   # 需要 x86 .NET 运行时
dotnet run --project samples/Seam.Sample/Seam.Sample.csproj
```

示例依次展示原始值、启用替换、禁用路由、`Dispose()` 后仍保留的原入口和显式 `Release()` 后的原始值。测试包括指令重定位、托管入口解析、托管静态/实例替换、非托管原函数回调、调用约定（x86 的 Cdecl/StdCall/ThisCall/Winapi 与栈参数）、GC 后委托存活、入口 landing pad 保留以及卸载恢复。

Release 构建和测试结果请以当前提交对应的 CI 为准。Windows x64、Windows x86 与 WSL Linux x64 已有实际执行验证；Android/macOS/ARM64 的设备执行仍需相应环境验证。

生成本地 NuGet 包：

```bash
dotnet pack Seam.csproj -c Release -o artifacts/packages
```

NuGet 包依赖 Iced，部署时应通过 NuGet 恢复传递依赖；直接引用 DLL 时需一并分发 `Iced.dll`。

## GitHub Actions 发布 NuGet

仓库包含 [`.github/workflows/nuget-publish.yml`](.github/workflows/nuget-publish.yml)。工作流会在 GitHub Release 发布时自动执行，也支持从 Actions 页面手动运行：

1. 在两个平台的 Release 配置上恢复、构建并运行测试。
2. 使用 `Seam.csproj` 的 `PackageVersion` 生成并校验 `.nupkg`。
3. 通过 NuGet.org Trusted Publishing 获取一小时有效的临时 API Key，再上传包。

手动运行时 `publish` 默认关闭，只生成工作流 artifact；需要上传时将其设为 `true`。Release tag 必须等于包版本 `1.0.0` 或 `v1.0.0`。

首次使用前，在 NuGet.org 的 **Trusted Publishing** 页面添加策略：

| 字段 | 值 |
| --- | --- |
| Repository Owner | `StArraySharp` |
| Repository | `Seam` |
| Workflow File | `nuget-publish.yml` |
| Environment | 留空 |

NuGet 用户名默认为 `StArray`。如账号名不同，在 GitHub 仓库的 Actions Variables 中设置 `NUGET_USER`。策略生效后，无需在 GitHub 保存长期 `NUGET_API_KEY` Secret；工作流通过 `id-token: write` 权限向 NuGet.org 交换临时 Key。
