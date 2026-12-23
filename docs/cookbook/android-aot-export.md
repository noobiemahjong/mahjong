# cookbook：Android NativeAOT 导出

本页给出在 Windows 开发机上使用 Godot 4.7.2（.NET 10）通过 `linux-bionic-arm64` 导出 Android NativeAOT APK 的前置检查、导出命令、产物验证与 `linux-bionic` 运行时约束。Windows 桌面端 AOT 导出见 [aot-export](aot-export.md)，AOT 配方见 [godot-aot](../reference/godot-aot.md)。

## 0. 前置自检

| 项 | 要求与检查 |
|---|---|
| .NET SDK | `dotnet --list-sdks` 含 `10.0.401`（与 `global.json` 一致） |
| JDK | OpenJDK 17，且在 Godot 编辑器设置 `Export -> Android -> Java SDK Path` 指向正确目录 |
| Android SDK | 在 Godot 编辑器设置 `Export -> Android -> Android SDK Path` 指向本机 SDK 目录（含 `platform-tools/adb`） |
| Android NDK | 优先使用 NDK r27（避免 NDK r29 在 `.NET 10` NativeAOT 链接阶段的符号回归问题） |
| Godot 与模板 | Godot 4.7.2 mono 控制台版与对应版本导出模板，且已安装 Android Build Template |
| 发布密钥库 | 仅 `--export-release` 必需；调试验证可直接走 `--export-debug` 使用内置调试签名 |

## 1. 工程与导出预设配置

1. 客户端工程文件 `src/Mahjong.Client/Mahjong.Client.csproj` 保持对桌面端与 `linux-bionic-*` 开启 `PublishAot`，仅对传统 `android-*`（Mono）关闭，并为 `linux-bionic-*` 注入实验性编译与 NDK 链接参数：

```xml
<PropertyGroup Condition="$([System.String]::Copy('$(RuntimeIdentifier)').StartsWith('linux-bionic'))">
  <DisableUnsupportedError>true</DisableUnsupportedError>
  <PublishAotUsingRuntimePack>true</PublishAotUsingRuntimePack>
</PropertyGroup>

<ItemGroup Condition="$([System.String]::Copy('$(RuntimeIdentifier)').StartsWith('linux-bionic'))">
  <LinkerArg Include="-Wl,--undefined-version" />
</ItemGroup>
```

2. 4 个反射/宿主入口程序集（`Mahjong.Client`、`Mahjong.Session`、`Mahjong.Core`、`GodotSharp`）均保留在 `<TrimmerRootAssembly>` 中，防止 NativeAOT 裁剪掉 Godot 绑定元数据。

3. 导出预设 `src/Mahjong.Client/export_presets.cfg` 包含两个 Android 预设：`Android`（列于 `[runnable_presets]`，供编辑器一键推真机调试）与 `Android Release`（不列于 `[runnable_presets]`，专供 CLI `--export-release`，默认输出 `build/android/Mahjong-aot.apk`）。关键选项如下：

| 选项 | 取值 |
|---|---|
| `Advanced Options` | 开启（否则界面隐藏 `linux-bionic` 开关） |
| `Use Gradle Build` | `true` |
| `Android Use Linux Bionic` | `true` |
| `Architectures` | 勾选 `arm64-v8a` |
| `dotnet/include_scripts_content` | `false` |
| `dotnet/include_debug_symbols` | 正式发包设为 `false`，避免附带 `.pdb` |

## 2. Windows 本机导出步骤

无需 WSL2，直接在当前 PowerShell 会话中将 NDK 27 的 `clang` 置顶到 `Path`（不污染系统全局环境变量），再调用 Godot CLI 导出。

1. 将 NDK 27 工具链置顶到当前会话 `Path` 并确认命中 Android NDK 的 `clang`（输出须带 `Android` 字样）：

```powershell
$ndk27 = "$env:LOCALAPPDATA\Android\Sdk\ndk\<27.x.xxxxx>"
$env:Path = "$ndk27\toolchains\llvm\prebuilt\windows-x86_64\bin;$env:Path"
clang --version
```

2. 导出调试签名 APK（走 Godot 默认调试密钥库，同样触发 `linux-bionic-arm64` NativeAOT）：

```powershell
& "D:\Program Files\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe" `
  --headless --path "E:\learn\mahjong\src\Mahjong.Client" `
  --export-debug "Android" "E:\learn\mahjong\build\android\Mahjong-aot-debug.apk"
```

3. 导出正式签名 APK 时，先用 `keytool` 生成密钥库（本机私有路径与凭据约定可写在 `.git/info/exclude` 排除的 `CLAUDE.local.md`，仓库内禁止写入明文密码），再通过环境变量传入签名凭据并使用 `Android Release` 预设执行 `--export-release`。同时设置 `GRADLE_OPTS=-Dorg.gradle.daemon=false` 避免 Gradle Daemon 占住输出句柄。

```powershell
# 仅首次创建密钥库时执行
keytool -v -genkey -keystore E:\learn\mahjong\build\android\release.keystore -alias mahjong -keyalg RSA -keysize 2048 -validity 10000

$env:GODOT_ANDROID_KEYSTORE_RELEASE_PATH = "<keystore 绝对路径>"
$env:GODOT_ANDROID_KEYSTORE_RELEASE_USER = "<alias>"
$env:GODOT_ANDROID_KEYSTORE_RELEASE_PASSWORD = "<password>"
$env:GRADLE_OPTS = "-Dorg.gradle.daemon=false"

$godot = "D:\Program Files\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe"
$apk = "E:\learn\mahjong\build\android\Mahjong-aot.apk"
New-Item -ItemType Directory -Force (Split-Path $apk) | Out-Null
$startTime = Get-Date
$log = Join-Path (Split-Path $apk) "export.log"

$proc = Start-Process -FilePath $godot -PassThru -NoNewWindow `
  -ArgumentList @("--headless", "--path", "E:\learn\mahjong\src\Mahjong.Client", "--export-release", "Android Release", $apk) `
  -RedirectStandardOutput $log -RedirectStandardError ($log + ".err")

# 等待导出完成：Godot 4.7.2 在 [ DONE ] export 后可能卡在退出清理阶段
$doneAt = $null
while (-not $proc.HasExited) {
    Start-Sleep -Seconds 2
    if (-not $doneAt -and (Test-Path $apk) -and (Get-Item $apk).LastWriteTime -ge $startTime `
        -and (Select-String -Path $log -SimpleMatch "[ DONE ] export" -Quiet -ErrorAction SilentlyContinue)) {
        $doneAt = Get-Date
    }
    if ($doneAt -and ((Get-Date) - $doneAt).TotalSeconds -ge 10) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        break
    }
}
Get-Content $log -Tail 20
```

## 3. 产物断言与真机验证

1. 编译中间产物检查：`src/Mahjong.Client/.godot/mono/temp/bin/ExportRelease/linux-bionic-arm64/native/Mahjong.Client.so`（或 `ExportDebug` 对应目录）存在且体积在二十兆级，证明 NativeAOT 链接完成。

2. APK 包体检查：解压或列出 APK 内容，确认 `lib/arm64-v8a/` 包含原生 `.so`，且包内不含 `Mahjong.Client.dll`、`Mahjong.Core.dll`、`Mahjong.Session.dll` 等托管 IL 程序集。

3. 真机日志抓包：安装 APK 后用 `adb logcat` 监控 Godot 输出、Java/C# 异常与原生崩溃栈：

```powershell
adb logcat -c
adb logcat -v time godot:V AndroidRuntime:E DEBUG:V linker:E *:S | Tee-Object -FilePath E:\learn\mahjong\build\android\crash.log
```

若发生原生信号崩溃且主日志信息不足，紧接着导出 `crash` 缓冲区：

```powershell
adb logcat -d -b crash | Out-File E:\learn\mahjong\build\android\crash-buffer.log -Encoding utf8
```

4. 正常预期日志：启动阶段出现 `ERROR: Can't open dynamic library: libmonosgen-2.0.so` 属于 Godot 先探测 Mono、失败后回退到 NativeAOT 的正常无害日志，不代表加载失败。

## 4. linux-bionic 运行时约束与代码规范

`linux-bionic` 运行时只携带 Android Bionic libc，不带 OpenSSL 与 Android JNI 加密桥；调用依赖原生加密层的 .NET BCL API 会在真机直接触发 `SIGABRT`（`libc.so abort`）。

| 受限 API 类别 | 仓内规范与替代实现 |
|---|---|
| `SHA256`、`IncrementalHash` 等哈希类 | 统一使用 `src/Mahjong.Core/Crypto/ManagedSha256.cs`（纯托管 FIPS 180-4 实现，支持一次性 `HashData` 与流式增量接口，与 .NET 原生 `SHA256` 逐字节一致） |
| `System.Security.Cryptography.RandomNumberGenerator` | 一次性非确定性熵源（昵称、房间码、RoomId、回放 id、新局初始种子）统一使用 `src/Mahjong.Core/Crypto/EntropySource.cs`（Windows 走 BCrypt，非 Windows 读 `/dev/urandom`）；确定性对局与回放继续使用带种子的确定性 PRNG，互不混淆 |
| `HttpClient`（HTTPS）、`ClientWebSocket`（WSS） | 避免在客户端直接调用 .NET TLS 栈；需要 HTTPS/WSS 时改用 Godot 原生网络 API |
| `CryptographicOperations.FixedTimeEquals` | 纯托管字节比对，不触碰 OpenSSL，可正常保留 |

`EntropySource` 与 `ManagedSha256` 均位于 `Mahjong.Core`，供 `Mahjong.Session` 与 `Mahjong.Client` 复用，不引入 `System.Net`，也不在 `Mahjong.Session` 中触发 `SessionAssemblyDependencyTests` 禁用的 `System.IO` 或 `Random.Shared` token。

## 5. 失败处置

| 现象 | 处置 |
|---|---|
| `clang --version` 无 `Android` 字样或链接报不识别参数 | NDK 路径未排在系统其它 LLVM 之前；重新在当前终端将 NDK 27 `bin` 置顶到 `Path` |
| NDK 29 下 NativeAOT 链接报符号或 `libc++` 冲突 | 切换当前会话 `Path` 指向 NDK 27 的 `toolchains\llvm\prebuilt\windows-x86_64\bin` |
| `--export-release` 报 `找不到发布密钥库` | 核对环境变量 `GODOT_ANDROID_KEYSTORE_RELEASE_PATH` / `_USER` / `_PASSWORD`（或本机 `CLAUDE.local.md` 约定），临时验证可改用 `--export-debug` |
| `[ DONE ] export` 后报 `EditorSettings not instantiated yet when getting setting "export/android/shutdown_adb_on_exit"` 并卡住 | Godot 4.7.2 无头退出阶段竞态（即使使用非 runnable 预设也会触发），此时 APK 已写入并签名；按 §2 包装脚本结束本次 Godot 子进程 PID，再按 §3 校验 APK `.so` 与无托管 `.dll` |
| 真机启动闪退，`crash` 日志出现 `libc.so (abort)` | 检查崩溃前最后一条 `godot` 日志定位业务入口，排查是否新增了依赖 OpenSSL 的 `System.Security.Cryptography` 或 .NET HTTPS 调用 |
| `logcat` 出现 `libmonosgen-2.0.so not found` 但游戏正常运行 | Godot 回退 NativeAOT 的预期日志，无需处理 |
