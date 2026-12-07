# Seam 的安全提交、路由与回收

本文说明针对原版本六项审查所做的补充及仍需宿主承担的责任。新的安全边界是：**首次修改入口和最终恢复入口必须经过显式协调；正常启用、禁用只原子切换数据指针；准备原函数和启用替换分为两个阶段。**

这套接口适用于宿主能够协调全部目标调用的场景。它没有内置任意平台、任意原生线程的停止世界能力，不能仅凭存在一个协调器对象就认定第三方图形驱动或系统线程已经安全停止。

## 六项审查的处理情况

| 审查问题 | 补充方式 | 仍存在的边界 |
| --- | --- | --- |
| 多字节入口补丁缺少线程冻结或原子提交 | 第一次 `Enable()` 修改入口及 `Release()` 恢复入口前，必须由 `SeamOptions.PatchCoordinator` 提供排他 scope；未配置时拒绝这些操作。准备阶段不修改原入口。 | 入口补丁仍是多字节写入；正确性依赖协调器确实覆盖所有可能执行相关代码的线程。内置协作式实现不冻结未登记线程。 |
| x64 固定 14 字节入口，短函数、导出 thunk 容易失败 | 使用目标附近的 relay，将 x64 常规入口跳转缩短到 5 字节；在受限深度内解析已识别的原生入口 thunk，并检查空指针、循环和指令边界。 | 小于所需完整指令长度的真实函数仍可能拒绝。跳板分配、目标地址可达性和已识别 thunk 形式都有范围限制，不能据此承诺所有 GL/Vulkan 导出兼容。 |
| `Dispose()` 立即恢复入口和释放 trampoline | `Dispose()` 只禁用路由，保留入口 relay、trampoline、委托及托管桥接资源，由进程级注册表继续持有。真正回收使用显式 `Release()`。 | 保留资源会占用内存；不能通过 Mod 的普通 `Dispose()` 隐式卸载仍可能被原生线程引用的入口。 |
| 回滚、外部补丁校验不能保证并发安全 | 保留原字节校验、安装回滚和失败时保留必要资源的策略，同时要求入口写入发生在协调器排他 scope 内。 | 异常处理不能修复已经执行了部分补丁的线程；未满足协调条件时，不能依赖回滚保证进程安全。 |
| ARM64/Android 的真实环境前提不充分 | 保留 BTI/PAC、PC 相对寻址、缓存同步、页保护及系统执行内存策略的明确限制；遇到不支持的条件应拒绝。 | Android、macOS、ARM64 的设备运行验证仍然必要。代码生成测试和 x64 测试不能代替目标设备验证。 |
| 既有测试用大量 NOP，未覆盖安装/卸载并发 | 补充无人工 NOP 填充的短体和入口 thunk 测试、缺少协调器时的拒绝测试、Prepare/Enable 发布顺序和并发路由切换测试。 | 这些测试只验证对应的同步协议与指令形式，不证明任意未登记原生线程可以安全地并发安装或回收。以实际执行的测试结果为准，本文不声明测试通过数量。 |

## 首次安装和最终回收必须先协调

`ISeamPatchCoordinator.EnterPatch(SeamPatchContext)` 返回前，必须满足以下条件：

1. 已经执行目标函数、入口 relay 或 trampoline 的相关线程，均已离开需要修改或回收的代码范围。
2. 在返回的 scope 释放前，不允许新的调用进入这些范围。
3. 条件同时适用于托管调用者、原生调用者和从原生代码进入托管替换的调用者。

`SeamPatchContext` 包含地址、长度和 `Install`、`Remove`、`Quiesce` 操作类型。宿主实现可以根据上下文选择自己的线程登记、原生线程停驻或其他排他协议。协调器内部的互斥锁不能自动证明线程的指令指针和返回地址已经离开原生代码。

库等待协调器排他 scope 时，不应持有安装注册表的全局锁，否则已登记的业务回调若也需要该锁，可能与安装线程互相等待。取得排他 scope 后，还需重新核验 Hook 状态及入口内容，再进行实际写入。

`SeamOptions.PatchCoordinator` 默认不提供假定安全的空实现。未配置协调器时允许 `PrepareManaged` / `PrepareUnManaged`，以便提前取得原函数；首次启用、显式回收和排空操作会拒绝执行。已经安装入口后的普通原子路由切换不需要再次写入口。

## 内置协作式协调器如何使用

`SeamCooperativeCoordinator` 用读 scope 登记调用，用写 scope 排空已有调用并排除新调用。它只适合能够约束所有入口调用的宿主：

```csharp
using var coordinator = new SeamCooperativeCoordinator(TimeSpan.FromSeconds(10));
var options = new SeamOptions { PatchCoordinator = coordinator };

// 每个可能的调用点都必须使用同一个 coordinator。
using (coordinator.EnterExecution())
{
    InvokeTargetOrOriginal();
}
```

上述 Execution scope 必须覆盖一次调用的整个持续时间，包括经过入口跳转、relay、replacement、原函数 trampoline，以及替换内部调用原函数的过程。在注册表或 dispatcher 中只登记业务回调，不能覆盖回调前后仍在执行的原生入口或 trampoline。

Execution scope 可以在同一线程嵌套，因此替换调用原函数时可以沿用已有 scope，或进入嵌套 scope。scope 必须由进入它的线程释放，不能跨 `await`、线程切换或协程挂起。持有 Execution scope 时请求 Patch/Quiesce 会立即拒绝，避免等待当前调用自身退出造成死锁；应先离开该调用，再从控制线程执行管理操作。

**第三方图形线程、驱动回调、系统自有线程若没有参加这个协议，就不受内置协调器保护。** 即使所有 C# 业务回调都已停止，也不能推断原生调用栈已经离开入口、relay 或 trampoline。此类集成需要宿主提供能实际覆盖这些线程的 `ISeamPatchCoordinator`；若无法证明排他条件，就不应执行首次安装或最终回收。库没有内置一个以 `SuspendThread` 或托管 signal handler 冒充跨平台线程冻结的实现。

## Prepare → 发布 original → Enable

需要在替换中调用原函数时，应使用分阶段 API。准备阶段生成原函数 trampoline、托管桥接及路由所需资源，但不改变目标入口，也不启用替换：

```csharp
Func<int, int> original = null!;
Func<int, int> replacement = value => original(value) + 100;

SeamHook hook = Seam.PrepareManaged(
    methodInfo, replacement, out original, options);

// 若还有 dispatcher、GCHandle 或其他回调状态，必须在这里完成发布。
// 所有可能执行目标的线程，早已按同一协调器协议登记。
hook.Enable();
```

非托管入口对应 `Seam.PrepareUnManaged(functionAddress, replacement, out nint originalAddress, options)`。调用者应在 `Enable()` 前将指针转换为匹配 ABI 的委托，并发布给替换使用。准备期间只能调用库明确提供的 original 入口，不应假定目标原入口已经被替换。

这样可以避免另一线程在便利方法返回前进入 replacement，而 replacement 捕获的 original 或 dispatcher 状态尚未就绪的窗口。若状态发布跨线程，还需使用锁、`Volatile`、`Interlocked` 等适当的发布协议。路由指针的原子交换不能让在 `Enable()` 之后才赋值的业务状态提前可用。

## 安装之后，Enable/Disable 只切换数据路由

第一次 `Enable()` 在协调器排他 scope 中把目标入口接到常驻 relay。relay 读取一个自然对齐的可写指针槽，选择 replacement 或原函数 trampoline。

后续 `Enable()` / `Disable()` 通过原子操作更新该指针槽，不再反复覆盖入口指令或已执行的 relay 指令。可执行代码页与可写路由数据页分开保护，避免为了切换路由持续开放可执行页写权限。

这里的原子性是**路由指针的一次完整切换**，不包括业务数据、替换对象状态或多字节入口修改。切换发生时已读取旧路由的线程仍可能继续调用旧 replacement；`Disable()` 返回不代表所有旧回调已经结束。因此，禁用后立即销毁回调依赖的 Mod 状态，仍可能与既有调用竞争。

## 禁用、排空与释放是不同操作

| 操作 | 路由结果 | 是否等待已有调用 | 是否恢复入口或释放代码 |
| --- | --- | --- | --- |
| `PrepareManaged` / `PrepareUnManaged` | 目标入口尚未安装补丁 | 不负责排空业务调用 | 只分配、准备资源 |
| 首次 `Enable()` | 接入 relay 并选择 replacement | 由显式协调器保证排他 | 修改一次原入口，保留资源 |
| 后续 `Enable()` / `Disable()` | 原子选择 replacement / original | 不等待已选取旧路由的线程 | 不改入口、不释放 |
| `Dispose()` | 等同普通禁用 | 不自动排空 | 保留常驻代码、委托与注册表项 |
| `Quiesce()` | 先禁用，再取得排他 scope | 由协调器排空已登记调用 | 返回 `IDisposable`，持有期间禁止新登记调用；不隐式释放常驻入口 |
| `Release()` | 恢复原入口 | 必须通过协调器确认无人执行相关代码 | 校验入口后恢复字节，并显式回收资源 |

需要退出业务逻辑并销毁回调状态时，可在离开 Execution scope 后调用 `Quiesce()`，并在返回的排他 scope 持有期间处理状态。释放这个 scope 后，新的登记调用可以再次沿 original 路由运行。`Quiesce()` 只对协调器实际覆盖的调用有效。

不要在自己持有的 Execution 或 Quiesce scope 中再次调用需要同一协调器写 scope 的方法。若要最终 `Release()`，应在停止调用源、释放当前排他 scope 后，再让 `Release()` 自行进入协调器；宿主必须在这段时间持续禁止新的外部调用。

`Dispose()` 的语义与旧版不同：它不会释放 original 入口。因此应把常驻 Hook 注册表的生命周期提升到进程或宿主层；Mod 的普通启停只切换路由。原函数委托、原函数指针及其他代码地址在成功 `Release()` 后失效，不能再调用或向其他线程发布。

`Seam.ActiveHookCount` 表示已经安装入口的数量，禁用并不自动撤销已安装的入口。`Seam.RetainedHookCount` 还包括已登记的 prepared 和 disabled 句柄。保留项是为了保持晚到调用的代码和委托存活，不是内存已经回收的标志。

对非托管目标，宿主还必须维持目标模块本身的生命周期。保留一个裸函数地址不能阻止调用方卸载 DLL / shared object。真正卸载模块前，需要停止所有潜在调用并完成相应入口释放。

## 短入口和 thunk 支持的含义

x64 将原入口接到附近 relay 后，不必在每个常规目标序言中放入完整的 14 字节绝对跳转。relay 内部仍可使用完整绝对跳转，原入口只需容纳近距离跳转所需的完整指令。

原生 thunk 解析仅接受明确识别的入口形式，并设定追踪深度、循环和空目标检查。已登记的 Hook 必须先参与冲突检查，不能把本库已经写入的跳转继续当作新 thunk 追踪，从而绕开重复安装保护。解析后仍要验证实际目标的可读范围、指令边界、重定位能力及近地址分配结果。

函数名、导出表或 proc address 不能单独证明目标函数长度和调用约定。驱动私有 dispatch stub、认证指针、平台控制流校验以及多个导出共享实现的情况，仍需结合真实目标验证；遇到无法证明安全的序列时应失败。

## ARM64、运行时与系统策略限制

- ARM64 仍需满足固定指令对齐、近地址分配及直接跳回可达范围；位置相关指令必须受支持，否则拒绝迁移。literal load 的可达性与普通分支不同，不能通过放宽分配范围掩盖。
- 入口 BTI、隐式 PAC landing pad 和 trampoline landing pad 的处理不能推导出完整 BTI/CET/CFG 兼容。传统 PAC 序言的迁移前提仍为 `PACM=0`；arm64e 签名函数指针及依赖 PC 的新认证指令不在通用支持承诺内。
- trampoline 没有平台 unwind / CoreCLR GC 元数据。拒绝已知不安全序言能缩小风险，不能覆盖任意异常展开、异步栈遍历或原生异常传播。
- 托管 Hook 的 JIT、内联、分层编译、ReJIT、Hot Reload、泛型及特殊 ABI 限制继续有效。线程协调不解决运行时代码版本替换。
- Android SELinux、可执行映射策略、`/proc/self/maps` / 安全读取能力，以及 macOS hardened runtime、代码签名和 MAP_JIT 策略，仍可能阻止准备或安装。系统拒绝时应报告失败，不应声称 Hook 已安装。
- macOS、Android、ARM64、x86 和 musl 等未完成设备执行验证的组合，需要相应环境继续验证。平台实现、指令向量通过及设备实测必须分别报告。

## 验证应覆盖什么

新增回归的目标是检查具体承诺，而不是重复原有 NOP 序言示例：

1. 缺少 PatchCoordinator 时，准备阶段可完成，但首次启用、排空及最终回收被拒绝，且不留下未知入口修改。
2. 无人为 NOP 扩展的真实短函数，以及 5 字节直接 thunk、间接导出 thunk、负偏移、循环和不可读边界，按能力正确处理或拒绝。
3. Prepare 返回后先发布 original，Enable 后并发首次回调能够使用已经就绪的原函数及业务状态。
4. 多线程反复调用目标，同时切换已安装 relay 的数据路由，结果只能来自完整 original / replacement 路径；不执行字节撕裂的中间跳转。
5. 协作式协调器等待正在执行的 scope 退出，并在排他 scope 期间阻止新调用；超时、跨线程释放和自身升级必须明确失败。
6. `Dispose()` 后常驻资源仍保留，晚到调用可走 original；只有显式协调后的 `Release()` 才恢复入口并使代码地址失效。

这些测试不能证明未登记的驱动线程安全，也不能把业务 dispatcher 的 drain 等同于整个原生调用链的排空。对于自动图形 Hook 的替换集成，必须先满足宿主全部调用源的协调与模块生命周期前提，再比较平台覆盖和 API 兼容性。
