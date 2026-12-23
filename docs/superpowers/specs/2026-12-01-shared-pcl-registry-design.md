# 共享 PCL 注册表与旧 Reborn 设置迁移设计

- 日期：2026-12-01
- 状态：待用户批准
- 关联：issue #2；用户决策 m07849（方案 A）

## 1. 背景与目标

PCL Reborn 目前把设置写在 `HKCU\Software\PCLDebug`，并使用固定的零识别码 `0000-0000-0000-0000` 加密；原版 PCL 使用 `HKCU\Software\PCL` 和真实设备识别码。结果是与原版 PCL 同目录共存时，Reborn 读不到原版的微软登录信息。

目标是让 Reborn 与原版 PCL 共用 `HKCU\Software\PCL`，沿用原版的识别码与 DES 加密方式；首次升级时把旧 `PCLDebug` 中的数据按“PCL 优先”迁移进 PCL，迁移验证成功后删除 `PCLDebug`。

## 2. 非目标

- 不改变微软登录协议、账号格式或 DES 算法本身。
- 不迁移版本独立设置（`Sources.Instance`）和 `Setup.ini` 普通设置。
- 不覆盖原版 PCL 已有的账号、缓存和设置值。
- 不保留 `PCLDebug` 作为长期回退源；迁移成功后必须删除。
- 不处理多用户/漫游注册表场景。

## 3. 方案选择

考虑过三种做法：

- **A. 共用 PCL，PCL 优先，旧 PCLDebug 只补缺失项，验证后删除。** 用户已选。它满足“共用同一注册表与加密方式”，不会破坏原版数据，且可重复执行。
- **B. 继续写 PCLDebug，只读叠加 PCL 作为回退。** 会造成两个数据源、两套识别码，用户明确要求迁移后删除，排除。
- **C. 首次启动用 PCLDebug 覆盖 PCL。** 会破坏原版 PCL 的账号、缓存和设置，排除。

## 4. 设计

### 4.1 注册表命名空间与识别码

- `Plain Craft Launcher 2/Modules/ModSecret.vb:13` 的 `RegFolder` 从 `"PCLDebug"` 改为 `"PCL"`，注释同步改为“与原版 PCL 共用注册表”。
- `ModSecret.GetIdentify()`（`ModSecret.vb:561`）改为原版算法：
  1. `ApplicationStartTick < 1` 时返回 `"0000-0000-0000-0000"`。
  2. 读 `HKLM\SYSTEM\HardwareConfig` 的 `LastConfig`，默认 `"Unknown"`，转大写并 Trim 掉 `{}`。
  3. 读 PCL 的 `Identify` 种子；长度小于 3 时，用 `GetTimeMs().ToString() & My.Computer.Info.AvailablePhysicalMemory.ToString()` 生成种子，并写回 PCL。
  4. `hash = (LastConfig & seed).GetStableHashCode().ToString("X").EnsureLength("7"c, 16)`。
  5. 返回 `hash.Substring(4,4) & "-" & hash.Substring(12,4) & "-" & hash.Substring(0,4) & "-" & hash.Substring(8,4)`。
  6. 外层异常记录日志并返回零识别码，与原版一致。
- 绝不复制旧 `PCLDebug` 的 `Identify`，也绝不在 PCL 已有 `Identify` 时覆盖它。`ModBase.Identify`（`ModBase.vb:66`）在类型初始化时调用该函数；此时 `ApplicationStartTick`（`:58`）已先初始化。
- 因此 DES 密钥仍为 `"PCL" & Identify`，与 `Settings.vb:249/312/330` 现有逻辑一致。

### 4.2 启动时序

- `FormMain.xaml.vb:305` 现在调用 `Settings.TryImportLegacyLogin()`，改为调用新的 `Settings.MigrateLegacyRebornSettings()`。
- 调用位置保持在 `ApplicationStartTick = GetTimeMs()` 之后、`FrmLaunchLeft/FrmLaunchRight` 创建之前；此后所有 `Settings.Get/Set` 都直接面向 PCL。
- `ModMain.vb:894-895` 与 `ModEvent.vb:329` 的 `CustomEvent*` 通过 `RegFolder` 自动切到 PCL，无需单独改路径。

### 4.3 迁移算法

源：`HKCU\Software\PCLDebug`；目标：`HKCU\Software\PCL`。源不存在时直接返回。

1. **枚举源值。** 读取源键的全部值名；非字符串值记录警告后跳过，避免改变类型。
2. **跳过不可迁移项。** `Identify`、`LoginMsImportedFromPCL`、`CacheMsV2Migrated` 不按普通值处理。
3. **普通已知设置。** 遍历 `Settings.Entries` 中 `Source = Sources.Registry` 的项（排除上面三项和账号/缓存特例）：
   - 目标已有同名值时保留 PCL 值，不覆盖。
   - 目标缺失时：加密项先用旧零识别码 `PCL0000-0000-0000-0000` 解密；解密失败则中止整个迁移并保留 PCLDebug。非加密项直接使用原字符串。
   - 用 `entry.Set(value, Nothing)` + `entry.Save()` 写入，保证缓存与实际注册表一致；`CacheMsV2Expires` 等带类型的值按原字符串写入，读取时仍由 `Get` 转换。
4. **微软账号并集。** 解密源 `LoginMsJson`（旧零识别码）并解析为 JSON 对象；读取目标 `LoginMsJson`（PCL 识别码）并解析。目标已有账号优先；只把源中目标不存在的用户名加入。任一方 JSON 非法则中止迁移，保留 PCLDebug。有新增时用 `entry.Set/Save` 写回并回读深比较。
5. **当前账号缓存。** 以 `CacheMsV2OAuthRefresh/Access/ProfileJson/Uuid/Name` 非空且 `CacheMsV2Expires > 0` 作为“完整缓存”判据（沿用旧导入代码的标准）。
   - PCL 缓存完整：保留 PCL，不导入旧缓存；确保 `CacheMsV2Migrated = True`，防止 `FormMain.xaml.vb:528` 的老 `CacheMs*` 迁移覆盖它。
   - PCL 缓存不完整、旧缓存完整：用旧六项整组覆盖 PCL 缓存，并设 `CacheMsV2Migrated = True`。
   - 两边都不完整：不导入半残缓存；旧缓存视为不可用，允许随后删除。
6. **其他值。** `CustomEvent*` 按普通字符串复制（目标缺失时）。未知值也按“目标缺失才复制”处理；若能用旧零识别码成功解密，则按加密值重加密，否则原样复制并记录警告。
7. **校验。** 对每个本次写入的值回读目标原始值：加密项用 PCL 识别码解密后比较明文；账号比较合并后的 JSON；缓存逐项比较。任何一项不一致都保留 PCLDebug 并返回失败。
8. **删除。** 全部校验通过后，用 `Registry.CurrentUser.DeleteSubKeyTree("Software\PCLDebug", False)` 删除整棵旧键，再确认 `OpenSubKey` 返回 `Nothing`。删除失败只记录警告，保留源键，下次启动重试。

### 4.4 失败与幂等

- 任何一步失败都不删除 PCLDebug；下次启动重试。
- 因为 PCL 优先、账号只做并集、缓存只在 PCL 不完整时整组导入，重复执行不会重复添加账号或反复覆盖 PCL。
- 如果删除阶段失败但数据已全部迁移，下次启动会重新校验；由于 PCL 已有这些值，迁移会直接通过并再次尝试删除。
- 迁移日志只记录键名、数量和结果，不记录 token 明文。

### 4.5 删除旧导入代码

- 删除 `Settings.vb:462-674` 的“原版登录信息导入”整段：`LegacyRegFolder`、`LegacyLoginImportMarker`、`TryImportLegacyLogin`、`GetLegacyIdentify`、`TryReadLegacyEncrypted`、`TryReadRebornEncrypted`、`VerifyRebornEncrypted`。
- 这样不会再有代码写 `PCLDebug`，也不会用原版 PCL 的旧识别码重复导入。
- 保留 `DesEncrypt/DesDecrypt`，迁移和正常设置共用。

## 5. 关键约束与风险

- **识别码必须逐位复刻原版**：哈希片段顺序是 `4,12,0,8`，不是 `0,4,8,12`；种子生成是字符串拼接，不是数值相加。
- **PCL 已有数据不可覆盖**：普通设置按“目标存在即跳过”，账号按用户名并集，缓存只在 PCL 不完整时整组替换。
- **缓存标记联动**：`FormMain.xaml.vb:528` 的老迁移会在 `CacheMsV2Migrated=False` 时用 `CacheMs*` 覆盖 V2 缓存；迁移必须在 PCL 缓存完整时补写该标记。
- **非字符串注册表值**：当前 `RegistryUtils.Write` 写字符串；非字符串值跳过并记录，避免类型被静默改变。
- **并发运行原版 PCL**：两边写同一组键时以最后写入为准；迁移在启动早期完成，冲突窗口很小。设计不引入锁文件。
- **删除权限**：删除整棵键可能因 ACL 失败；失败时保留 PCLDebug，不影响已迁移数据。

## 6. 验证计划

1. **编译**：Release 构建通过，无新增警告/错误。
2. **加密兼容性**：用真实 PCL 的 `Identify` 与 `LoginMsJson`，按本设计算法解密，确认得到合法 JSON；与旧 `GetLegacyIdentify` 的结果逐字符比较。
3. **迁移冒烟**：先 `reg export` 备份 `HKCU\Software\PCL` 与 `PCLDebug`；启动 Reborn，检查：
   - `PCLDebug` 已删除；
   - PCL 原账号全部保留，旧 Reborn 独有账号已加入；
   - PCL 缓存未被旧缓存覆盖（原缓存完整时）；
   - 所有迁移后的加密值能用 PCL 识别码解密；
   - 登录页能显示账号，启动器可正常进入。
   如失败，用备份恢复并保留日志。
4. **复核**：提交前由独立 subagent 加载 `review-agent` 技能复核；复核问题修完再复核一轮。

## 7. 版本与发布

- 2.99.6.0 已推送，本次产品改动 bump 到 **2.99.6.1**。
- 同步：`ModBase.vb:9` 版本名、`:12` Release VersionCode 424、`:14` Snapshot 425；`AssemblyInfo.vb:54-55`；`FormMain.xaml.vb:14` 更新日志条件 `< 424`；`_release_notes.md` 标题与更新段。
- 提交/推送前完成编译、冒烟和 review-agent 复核。

## 8. 留给构建者的决定

- 迁移函数的具体拆分与私有辅助函数命名。
- 未知值的“尝试解密再决定”是否保留；若实现复杂，可退化为原样复制并记录警告。
- 日志文案与是否在迁移成功后弹一次提示（默认不弹，只写日志）。
