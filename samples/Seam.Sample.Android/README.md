# Seam.Sample.Android

.NET 11 Android 真机验证工程，用于在 Android ARM64 设备上实际执行 Seam 的托管与原生 detour。

## 环境

- .NET SDK **11.0.100**（工程目录内有独立 `global.json`；Android 在 .NET 11 上只支持 CoreCLR）
- `android` workload：`dotnet workload install android`（本文使用 37.2.31）
- Android SDK API 37、JDK 17
- 可选：NDK（仅在需要重新编译 `native/arm64-v8a/libseamtest.so` 时）

> 该工程有意不加入根目录的 `Seam.slnx`：仓库根 `global.json` 固定使用 .NET 10 SDK，而本工程需要 .NET 11 SDK。

## 构建、安装与运行

```bash
cd samples/Seam.Sample.Android
dotnet build -c Debug
adb install -r -t bin/Debug/net11.0-android/com.starraysharp.seam.sample-Signed.apk
adb shell am force-stop com.starraysharp.seam.sample
adb shell monkey -p com.starraysharp.seam.sample -c android.intent.category.LAUNCHER 1
adb logcat -s SeamDevice
```

也可以直接用 MSBuild 安装：

```bash
dotnet build -c Debug -t:Install
```

应用启动后会自动运行测试，结果同时显示在界面上并输出到 `logcat`（tag：`SeamDevice`）。

## 测试内容

| 测试 | 说明 |
| --- | --- |
| Native .so detour（单参数） | 对 NDK 编译的 `libseamtest.so` 中 `seam_test_add` 安装/调用 original/释放 |
| Native .so detour（10 参数） | `seam_test_mix(int, long, double, int×6, long)`：覆盖通用寄存器、浮点寄存器与栈传参 |
| Native libc detour（1 参数） | 对 bionic `libc.so` 的 `atoi` 安装/调用 original/释放 |
| Native libc detour（3 参数） | 对 `strtol(const char*, char**, int)` 安装/调用 original/释放 |
| Managed static detour | 对 CoreCLR JIT 编译的静态方法安装托管 detour，覆盖 GC、Disable/Enable/Release |
| Calling conventions | Cdecl / StdCall / ThisCall / Winapi / FastCall 在 ARM64 上的 CLR 行为探测 |
| Diagnostics | 统计目标地址 ±128 MB 范围内 `/proc/self/maps` 的映射与空洞 |

`native/seamtest.c` 是 `libseamtest.so` 的源码。重新编译（Windows）：

```bat
set ANDROID_NDK_HOME=D:\AndroidSDK\ndk\27.2.12479018
"%ANDROID_NDK_HOME%\toolchains\llvm\prebuilt\windows-x86_64\bin\aarch64-linux-android24-clang.cmd" ^
  -shared -fPIC -O2 -fvisibility=hidden -Wl,-z,max-page-size=16384 ^
  -o native\arm64-v8a\libseamtest.so native\seamtest.c
```

## 实测结果

设备：HUAWEI JEF-AN00，Android 12（API 31），arm64-v8a，.NET 11.0.0 CoreCLR。

![screenshot](screenshot.png)

```
PASS  Native .so detour (libseamtest.so)
PASS  Native .so detour (10 args, mixed types)
PASS  Native libc detour (atoi, 1 arg)
PASS  Native libc detour (strtol, 3 args)
FAIL  Managed static detour (CoreCLR JIT)
      Cannot allocate 8192 bytes within the Arm64 branch range of 0x76B864A718

Calling conventions (ARM64 has a single AAPCS64 ABI)
PASS  Cdecl  (aliased to AAPCS64)
PASS  StdCall  (aliased to AAPCS64)
INFO  FastCall: TypeLoadException: Unsupported unmanaged calling convention.
PASS  ThisCall  (aliased to AAPCS64)
PASS  Winapi  (aliased to AAPCS64)

Diagnostics
  JIT target 0x76B9162598
    256 of 256 MB mapped, gaps >= 8 KB: 0
  libc atoi  0x782D299D30
    247 of 256 MB mapped, gaps >= 8 KB: 1, largest gap 8935 KB
```

结论：

- Android ARM64 **原生 detour 可用**。`libseamtest.so` 和 `libc.so` 的 `atoi` 都能完成安装、调用 original、释放并恢复入口，说明 `mmap`/`mprotect`、ARM64 重定位和缓存同步在 Android 12 上工作正常。
- **多参数与混合类型 ABI 已验证**：10 参数函数同时覆盖 x0–x7 整数寄存器、d0 浮点寄存器、第 9/10 个参数的栈传参，以及 `long`/`double` 返回值；3 参数 `strtol` 覆盖指针与整数混合签名。替换函数调用 original 后所有参数和返回值都保持正确。
- **ARM64 没有独立的 StdCall/FastCall/ThisCall ABI**：CLR 把 Cdecl/StdCall/ThisCall/Winapi 都当作 AAPCS64，Hook 往返均通过；`CallingConvention.FastCall` 被 .NET CoreCLR 拒绝（`TypeLoadException`）。真正的约定差异只在 Windows x86 上存在，已由 [CallingConventionTests.cs](../../tests/Seam.Tests/CallingConventionTests.cs) 在 x86/x64 下覆盖。
- Android 上的 **托管 detour 当前受分配器限制**。ARM64 的 `B/BL` 只有 ±128 MB 范围，而 .NET 11 Android 的 CoreCLR 会在 JIT 代码周围保留巨大的代码堆地址空间：实测目标地址 ±128 MB 内 255/256 MB 已被映射，没有任何 ≥8 KB 的空洞，因此 `NativeMemory.Allocate(near:)` 无法放置 trampoline。
- 这意味着要让 `HookManaged` 在 Android/CoreCLR 上工作，需要为入口补丁增加**远跳转**方案（例如用 `movz/movk` + `br` 覆盖 20 字节，或在 CoreCLR 代码堆内分配 relay），而不是依赖入口附近的 trampoline 分配。
