# Adaptive Volume Equalizer

替代原 `VolumeEqualizerPlugin` 的自适应音量均衡器插件。

单个文件 `AdaptiveVolumeEqualizerPlugin.cs` 即可部署：TS3AudioBot 会在启动扫描插件目录时用内置
Roslyn 现场编译 `.cs` 插件，因此**不需要单独构建**，也不会因为运行环境框架版本不同而失配。

## 它做什么

一个单段 RMS 响度归一化器（AGC），输出响度趋向一个**固定目标**，同时让**约束/控制类参数**
根据素材慢速自适应。

- **固定不变（规范）**：`target`（目标响度）。它永远不参与自适应。
- **可自适应（约束/控制）**：
  - 提升上限 `maxgain`：根据实测电平调整。素材越响，允许的提升越小，避免把底噪一起抬起来；
    已经足够响的素材不加任何增益。
  - 释放时间 `release`：根据动态范围调整。动态范围越大，释放越慢，避免抽吸（pumping）。
- **每曲重置**：订阅 `PlayManager.BeforeResourceStarted`，每首曲目开始时清空自适应统计。

### 提升上限何时确定

上限按曲锁定，曲内不再变化（曲内漂移会被听成音量在动）。确定时机不是「曲首第一个块」，而是
**第一段真实信号之后的 1 秒**：

- 数字静音块（电平被钳到 `MinDb`）既不计时也不参与统计，所以静音开头会让上限保持 0，直到音乐出现。
- 窗口内取**最高**电平：由于 `上限 = NoiseCeilingDb - 电平`，越响的块算出的上限越小，
  因此淡入会按它最响的部分定界，整首不会被过度提升。
- 下界是 **0**，不是 3 dB：素材已经在天花板之上时上限为 0，不会被无条件放大。
  `MinAdaptiveMaxGainDb` 只在插件刚重载、还没有曲目起始时作为保守上限。
- 锁定那一刻直接按该电平定位增益，不靠 `GainRelease`（2 秒）慢慢爬，避免安静曲目前几秒偏轻。

判静音用的是「是否被钳到 `MinDb`」而不是噪声门 `GateDb`：用户把音量调得很低时，真实音乐也可能低于
`GateDb`，若把它当作静音，上限会整首锁在 0。

### 为什么 target 不参与自适应

归一化的本质是一个不变量：「无论输入是什么，输出都趋近 T」。如果 T 本身依赖输入，参照系就消失
了，系统在数学上不再是归一化器，甚至可能正反馈发散。而 `maxgain`/时间常数只改变「如何逼近
T」，不改变 T 本身，所以自适应它们是安全的——前提是**变化足够慢**，否则会从响度归一化漂移成
动态压缩（那会抹平曲内动态，同样违背初衷）。本实现把自适应的更新限速在每秒一次、带迟滞
（0.5 dB）和逐步逼近（0.25 系数），并把时间常数限制在 0.3–2.5 s。

## 命令

与原插件同名同权限（`cmd.equalizer.*`，已存在于 `rights.toml`）：

- `!equalizer` — 显示状态（开关、自适应、target、maxgain/有效 maxgain、当前增益）
- `!equalizer on` / `off` / `toggle`
- `!equalizer target <dBFS>` — 目标响度，范围 -30..0，默认 -16
- `!equalizer maxgain <dB>` — 提升上限（用户设的硬上限），范围 3..30，默认 15
- `!equalizer adaptive on|off|toggle` — 自适应参数开关
- `!equalizer reset` — 手动清空自适应统计

## 参数持久化

用户可调的四个参数（开关 `enabled`、`adaptive`、`target`、`maxgain`）会持久化到插件目录下的
`AdaptiveVolumeEqualizer.settings.json`：

- 任何修改命令（`on`/`off`/`toggle`/`target`/`maxgain`/`adaptive`）成功后立即写盘，写入采用
  「临时文件 + 替换」，避免中途崩溃留下半截文件。
- 插件 `Initialize()` 时读回，因此重启 bot 或卸载后重新加载插件（见「部署」）参数保持不变。
- 读取时按命令的合法范围钳制（`target` −30..0、`maxgain` 3..30），文件缺失或损坏则回退到
  源码默认值并记一条 warn 日志，不影响插件加载。
- 文件位置由 `ts3audiobot.toml` 的 `plugins.path` 决定，与该配置项相同的基准目录解析，
  所以和插件文件永远在同一目录。

**不持久化**的是运行时量：当前增益、自适应算出的 effective maxgain、每曲重置的噪声底/峰值统计。
这些本来就是随素材变化的派生值，固化没有意义。

恢复出厂值：删除该 JSON 文件后重载插件。

## 在管线中的位置

插在 `Player.StallCheckPipe` 之后、`EncoderPipe` 之前：

```
FfmpegProducer -> MusicVolumeProducer -> MergePipe -> TimePipe -> CheckActivePipe -> StallCheckPipe
  -> [Equalizer] -> EncoderPipe

TtsSource ---------(MergePipe.Add)-----^
```

音乐音量已不再由 `VolumePipe` 施加：它移到了 `MusicVolumeProducer`，只包住音乐源（`MusicVolumeProducer`
是 `MergePipe` 的固定成员）。`VolumePipe` 仍作为属性存在，但**不在输出链上**。

为什么 Equalizer 在音乐音量之后：这样归一化不会把用户用 `!volume` 设的音量抵消掉。插件每 500 ms 采样
`player.Volume`，把目标响度按用户音量平移（`TargetDb + userDb`），因此 `!volume` 与播报压低都仍然生效。

**已知限制**：Equalizer 位于 `MergePipe` 之后，所以它同样作用于混入的音乐之外的音频——目前就是
ChatBridge 的 TTS 播报。播报期间 `HoldGain` 只冻结「是否更新增益」，不会把增益清零，因此人声会继承
音乐当时的增益（0 到 `maxgain` 之间）。若要让播报完全不受影响，需要把归一化移到音乐分支
（`MusicVolumeProducer` 与 `MergePipe` 之间），这会改动 `Player` 的建链方式。

`Dispose` 时会把管线接回原样。

## 部署

下文路径均相对**仓库根目录**。插件目录由 `ts3audiobot.toml` 的 `plugins.path` 指定
（当前为 `plugin`，相对运行目录），即 `TS3AudioBot/bin/Release/netcoreapp3.1/plugin/`。

1. 复制源码到插件目录（在仓库根执行）：

   ```
   cp PluginSources/AdaptiveVolumeEqualizer/AdaptiveVolumeEqualizerPlugin.cs \
      TS3AudioBot/bin/Release/netcoreapp3.1/plugin/
   ```

2. 让新插件生效：重启服务，或卸载后重新加载（只 `load` 对已激活的插件是空操作）：

   ```
   !plugin unload AdaptiveVolumeEqualizerPlugin.cs
   !plugin load AdaptiveVolumeEqualizerPlugin.cs
   ```

   重载会重建音频管线，正在播放的歌会短暂中断，自适应统计与当前增益归零重收敛；
   用户参数因已持久化而保留。若需要在重载后接着听，先记录当前曲目的 URI 与进度，重载后
   `!play <URI>` 再 `!seek <秒>`。

### 仅从旧版本升级时需要

如果目标环境里还放着旧的 `VolumeEqualizerPlugin.dll`，必须先停用它——两个插件都会注册
`equalizer` 命令，同时启用会因命令冲突导致其中一个加载失败。`PluginManager` 会忽略带有
`<文件名>.ignore` 的插件：

```
touch TS3AudioBot/bin/Release/netcoreapp3.1/plugin/VolumeEqualizerPlugin.dll.ignore
```

新部署无需此步；确认新插件工作正常后可连同 `.dll` / `.pdb` / `.ignore` 一并删除。

## 可选：预编译成 DLL

若运行环境里 `.cs` 运行时编译不可用（例如内嵌 Roslyn 无法读取过新的程序集元数据），可用附带的
`AdaptiveVolumeEqualizer.csproj` 预编译：

```
dotnet build PluginSources/AdaptiveVolumeEqualizer/AdaptiveVolumeEqualizer.csproj -c Release -o out
cp out/AdaptiveVolumeEqualizerPlugin.dll TS3AudioBot/bin/Release/netcoreapp3.1/plugin/
```

该 csproj 通过 `BinDir` 属性引用已部署的 `TS3AudioBot.dll` / `TSLib.dll`，需要把 `BinDir`
指向实际的运行目录。

## 已验证 / 未验证

- 已验证：源码用 .NET SDK 针对已部署的 `TS3AudioBot.dll`/`TSLib.dll` 编译通过（0 警告 0 错误），
  即所有类型引用、方法签名、命令属性与 C# 8 语法均正确。
- 已验证（单元级）：把插件源码编进临时探针，直接向 `AdaptiveEqualizerPipe` 喂 PCM 块验证增益行为。
  同一段 -30 dBFS 素材、用户音量 80/60/40 时增益为 0/0/+0.5 dB（修复前恒为 +3 dB）；首块为静音与
  首块为正常音乐得到相同的锁定上限（修复前相差 11.5 dB）；1 秒淡入按最响部分锁定；`adaptive off`
  仍直接用 `maxgain`；安静素材仍能取得 `maxgain` 内的大部分提升；`HoldGain` 期间增益不被改写。
- 已验证（运行实例）：`target -18` 与 `maxgain 5` 改完 unload+load 后仍保留，设置文件内容与状态一致；
  恢复的 `maxgain` 在重载后立刻作为生效上限，无需等自适应收敛。
- 未验证：真实 ffmpeg 流里静音/淡入开头的出现频率；实际听感与削波（只在 `int16` 处钳位，没有
  限幅器）；仓库单测套件——它面向 `netcoreapp3.1`，在只有 .NET 10 运行时的机器上 testhost 拒绝启动，
  且该测试工程不包含本插件源码。
