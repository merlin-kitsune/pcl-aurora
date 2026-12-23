# 共享 PCL 注册表迁移 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use subagent-driven-development (recommended) or executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 PCL Reborn 与原版 PCL 共用 `HKCU\Software\PCL` 和同一套识别码/DES 加密，并把旧 `PCLDebug` 按“PCL 优先”迁移后删除。

**Architecture:** `ModSecret.GetIdentify` 复刻原版设备识别码；新增独立迁移模块，直接以 `RegistryKey` 操作源/目标，便于用临时注册表键做无 GUI 测试；`Settings` 只保留启动调用、缓存失效和加密辅助。迁移先写缺失值、账号并集、缓存按完整性处理，逐项回读校验后才删除源键。

**Tech Stack:** VB.NET / .NET Framework 4.8 / WPF / Microsoft.Win32.Registry / Newtonsoft.Json / DES。

**Spec:** `docs/superpowers/specs/2026-12-01-shared-pcl-registry-design.md`

## Global Constraints

- 文本 UTF-8 无 BOM；遵循现有 VB.NET 风格，不引入新依赖。
- 版本从 2.99.6.0 bump 到 **2.99.6.1**：Release VersionCode 424、Snapshot 425。
- 绝不覆盖 PCL 已有普通设置；账号按用户名并集；缓存只在 PCL 不完整时整组导入。
- 迁移校验失败时保留 `PCLDebug`；删除失败也保留，下次启动重试。
- 提交前必须由独立 subagent 加载 `review-agent` 复核，并完成真实启动冒烟。
- 当前版本已推送，产品改动必须与 2.99.6.1 bump 同一提交，不得在 2.99.6.0 上追加发布改动。

## Review Focus

- 原版 `LoginMsJson` / 缓存必须能用复刻的识别码解密；识别码哈希片段顺序是 `4,12,0,8`。
- PCL 已有账号、缓存、普通设置不得被旧 Reborn 值覆盖。
- 迁移中途失败不得删除 `PCLDebug`；重复执行不得重复添加账号。
- `CacheMsV2Migrated` 与 `FormMain.xaml.vb:528` 老迁移的联动不得让 V2 缓存被 `CacheMs*` 覆盖。
- 非字符串注册表值、未知键和删除权限异常不得导致静默丢数据。

---

### Task 1: 复刻识别码并切换到 PCL 命名空间

**Files:**
- Modify: `Plain Craft Launcher 2/Modules/ModSecret.vb:13`（`RegFolder`）
- Modify: `Plain Craft Launcher 2/Modules/ModSecret.vb:561-563`（`GetIdentify`）
- Test: `.ci-tmp/identify-parity.ps1`（临时脚本，不提交）

**Interfaces:**
- Consumes: `ModBase.ApplicationStartTick`、`ModBase.GetTimeMs()`、`Settings.Get/Set("Identify")`、`GetStableHashCode`、`EnsureLength`。
- Produces: `ModSecret.GetIdentify() As String`，返回 `####-####-####-####`；`ModSecret.RegFolder = "PCL"`。

- [ ] **Step 1: 写识别码对照脚本**

脚本加载 `Plain Craft Launcher 2\bin\Release\Plain Craft Launcher 2.exe`，反射调用 `PCL.ModSecret.GetIdentify`；同时按原版规则（`LastConfig` + PCL `Identify` 种子，哈希后按 `4,12,0,8` 拼接）独立计算期望值。断言两者相等，并用返回值作为 DES 密钥解密 PCL 的 `LoginMsJson`，确认得到合法 JSON 且账号数大于 0。

- [ ] **Step 2: 运行脚本确认现状失败**

Run: `powershell -NoProfile -ExecutionPolicy Bypass -File .ci-tmp/identify-parity.ps1`
Expected: FAIL；当前 `GetIdentify` 固定返回零识别码，解密 `LoginMsJson` 失败或值不相等。

- [ ] **Step 3: 实现原版识别码**

把 `RegFolder` 改为 `"PCL"`。`GetIdentify` 按设计文档 4.1 实现：`ApplicationStartTick < 1` 返回零；`LastConfig` 默认 `"Unknown"`、大写、Trim `{}`；种子长度 <3 时用 `GetTimeMs().ToString() & My.Computer.Info.AvailablePhysicalMemory.ToString()` 生成并写回；哈希后按 `Substring(4,4)-Substring(12,4)-Substring(0,4)-Substring(8,4)` 拼接；异常记录日志并返回零。

- [ ] **Step 4: 构建并验证**

Run: `msbuild "Plain Craft Launcher 2\Plain Craft Launcher 2.vbproj" -p:Configuration=Release`
Expected: exit 0。

Run: `powershell -NoProfile -ExecutionPolicy Bypass -File .ci-tmp/identify-parity.ps1`
Expected: PASS，识别码相等且 `LoginMsJson` 解密为合法 JSON。

### Task 2: 新增可测试的迁移引擎

**Files:**
- Create: `Plain Craft Launcher 2/Modules/ModSettingsMigration.vb`
- Modify: `Plain Craft Launcher 2/Pages/PageSetup/Settings.vb`（`DesEncrypt/DesDecrypt` 改 `Friend`；新增启动包装、缓存失效和测试重载）
- Test: `.ci-tmp/migration-harness.ps1`（临时脚本，不提交）

**Interfaces:**
- Consumes: `Settings.Entries`、`Setting.Encrypted/Source`、`Settings.DesEncrypt/DesDecrypt`。
- Produces:
  - `Friend Function ModSettingsMigration.Migrate(sourcePath As String, destPath As String, identify As String) As Boolean`
  - `Friend Shared Function Settings.MigrateLegacyRebornSettings() As Boolean`
  - `Friend Shared Function Settings.MigrateLegacyRebornSettings(sourcePath As String, destPath As String, identify As String) As Boolean`
  - `Friend Shared Sub Settings.ClearRegistryCaches()`

- [ ] **Step 1: 写迁移夹具脚本**

用临时键 `HKCU\Software\PCLMigrationTest\Source` 与 `...\Dest`，通过反射调用 `Settings.DesEncrypt` 造零识别码加密值。至少覆盖：
1. 账号并集：Dest 有 `Shared/PclOnly`，Source 有 `Shared/OldOnly`；迁移后 `Shared` 保持 Dest token，新增 `OldOnly`。
2. 普通设置优先：Dest 已有 `UiLauncherThemeHide`、`LoginType`、`CustomEventFoo`；Source 值不同，迁移后 Dest 不变。
3. 缓存完整：Dest 六项完整，Source 六项不同；迁移后 Dest 缓存不变，`CacheMsV2Migrated=True`。
4. 缓存补全：Dest 缓存不完整，Source 完整；迁移后 Dest 六项等于 Source，标记为 True。
5. 加密迁移：Dest 缺失的加密项可用传入识别码解密回原明文。
6. 删除源键：成功后 `Source` 不存在。

脚本用反射调用 `Migrate(source, dest, identify)`，失败时清理临时键并以非零退出。

- [ ] **Step 2: 运行脚本确认失败**

Run: `powershell -NoProfile -ExecutionPolicy Bypass -File .ci-tmp/migration-harness.ps1`
Expected: FAIL，`MigrateLegacyRebornSettings` 三参重载不存在。

- [ ] **Step 3: 实现迁移模块与 Settings 包装**

迁移模块按设计文档 4.3 实现：已知 `Entries` 缺啥补啥；`LoginMsJson` 并集；缓存完整性判据为五个字符串非空且 `CacheMsV2Expires > 0`；未知值原样复制；每次写入记录到校验列表；全部通过才 `DeleteSubKeyTree`。`Settings` 包装负责调用、成功时 `ClearRegistryCaches`，三参重载供测试注入路径。

- [ ] **Step 4: 构建并跑夹具**

Run: `msbuild "Plain Craft Launcher 2\Plain Craft Launcher 2.vbproj" -p:Configuration=Release`
Expected: exit 0。

Run: `powershell -NoProfile -ExecutionPolicy Bypass -File .ci-tmp/migration-harness.ps1`
Expected: PASS，六个场景全过，临时键清理。

### Task 3: 接入启动并删除旧导入器

**Files:**
- Modify: `Plain Craft Launcher 2/FormMain.xaml.vb:305`
- Modify: `Plain Craft Launcher 2/Pages/PageSetup/Settings.vb:462-674`（删除整段旧导入区）
- Test: 真实启动冒烟 + `reg export` 备份

**Interfaces:**
- Consumes: Task 2 的 `Settings.MigrateLegacyRebornSettings()`。
- Produces: 启动时自动迁移；之后所有 `Settings` 与 `CustomEvent*` 直接读写 PCL。

- [ ] **Step 1: 替换启动调用**

`FormMain.New()` 中把 `Settings.TryImportLegacyLogin()` 改为 `Settings.MigrateLegacyRebornSettings()`，注释改为“首次启动把旧 PCLDebug 迁移到 PCL，成功后删除旧键”。

- [ ] **Step 2: 删除旧导入区**

删除 `Settings.vb` 中 `#Region "原版登录信息导入"` 到其 `#End Region` 的整段，确保不再引用 `LegacyRegFolder`、`LegacyLoginImportMarker`、`TryImportLegacyLogin`、`GetLegacyIdentify`、`TryReadLegacyEncrypted`、`TryReadRebornEncrypted`、`VerifyRebornEncrypted`。

- [ ] **Step 3: 构建**

Run: `msbuild "Plain Craft Launcher 2\Plain Craft Launcher 2.vbproj" -p:Configuration=Release`
Expected: exit 0，无新增编译错误。

- [ ] **Step 4: 备份真实注册表**

Run:
```powershell
reg export "HKCU\Software\PCL" .ci-tmp\pcl-backup.reg /y
reg export "HKCU\Software\PCLDebug" .ci-tmp\pcl-debug-backup.reg /y
```
Expected: 两个文件生成；记录当前 PCL 账号数、PCLDebug 是否存在。

- [ ] **Step 5: 真实启动冒烟**

启动 `Plain Craft Launcher 2\bin\Release\Plain Craft Launcher 2.exe`，等待 15 秒后关闭。检查：
- `HKCU\Software\PCLDebug` 不存在；
- PCL `LoginMsJson` 仍能用识别码解密，账号数不少于迁移前，旧 Reborn 独有账号已加入；
- PCL 原缓存未被覆盖（迁移前完整时）；
- 启动器能进入主界面/登录页，无迁移异常日志。

失败则 `reg import` 两个备份并保留日志。

### Task 4: 版本、更新日志、复核与提交

**Files:**
- Modify: `Plain Craft Launcher 2/Modules/Base/ModBase.vb:9,12,14`
- Modify: `Plain Craft Launcher 2/My Project/AssemblyInfo.vb:54-55`
- Modify: `Plain Craft Launcher 2/FormMain.xaml.vb:14`
- Modify: `_release_notes.md`
- Commit: 上述全部改动 + 设计/计划文档

- [ ] **Step 1: bump 到 2.99.6.1**

`VersionBaseName = "2.99.6.1"`；Release `VersionCode = 424`；Snapshot `425`；AssemblyInfo 两处 2.99.6.1；更新日志条件 `If LastVersion < 424 Then 'Release 2.99.6.1`。

- [ ] **Step 2: 更新 release notes**

标题改 2.99.6.1；新增 2.99.6.1 段：与原版 PCL 共用 `HKCU\Software\PCL`，首次启动自动迁移旧 `PCLDebug`，保留原版账号/缓存，成功后清理旧键。

- [ ] **Step 3: 重新构建并验证**

Run: `msbuild "Plain Craft Launcher 2\Plain Craft Launcher 2.vbproj" -p:Configuration=Release`
Expected: exit 0。

Run: `powershell -NoProfile -ExecutionPolicy Bypass -File .ci-tmp/identify-parity.ps1`
Expected: PASS。

Run: `powershell -NoProfile -ExecutionPolicy Bypass -File .ci-tmp/migration-harness.ps1`
Expected: PASS（临时键不影响真实注册表）。

检查 exe FileVersion/ProductVersion 均为 2.99.6.1。

- [ ] **Step 4: review-agent 复核**

用 subagent 加载 `review-agent`，只给目标、文件、期望不变量和可执行判据；复核发现必修问题修完后再次复核。复核和冒烟都通过才提交。

- [ ] **Step 5: 提交并推送**

```bash
git add "Plain Craft Launcher 2" _release_notes.md docs/superpowers
git commit -m "修复与原版 PCL 共用注册表并迁移旧设置"
git push reborn main
```
Expected: 远端 `reborn/main` 指向新提交；工作区只剩已知未跟踪的 `MerlinKitsune.bak.png`。
