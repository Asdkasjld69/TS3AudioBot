# AudioEffects

总输出音频效果链插件，插在 `AdaptiveVolumeEqualizer` 下游、`EncoderPipe` 之前。
音乐和 TTS 播报在 `MergePipe` 混成同一路流后都会经过它，因此一个效果器同时作用于两条音轨。

## 效果链

固定顺序：

```
EQ → Pitch → Reverb → Distortion → Compressor → Master → Limiter
```

- `eq` — 8 段参数均衡。每段可设 `type`（peak / lowshelf / highshelf / lowpass / highpass）、`freq`、`gain`、`q`。
- `pitch` — 变调（相位声码器时间伸缩 + 重采样），按半音升降调，`semitones` 范围 -12..12（负值低沉、正值尖锐），固定约 85ms 输出延迟，输出与输入等长。
- `reverb` — 立体声混响（Freeverb 式 8 梳状 + 4 全通），可调 `mix` / `roomsize` / `damp` / `width` / `predelay` / `wet`。
- `distortion` — 失真/炸麦，`mode` 可选 soft（tanh）/ hard（硬削波）/ fold（折叠），带 `drive` / `tone` / `output` / `mix`。
- `compressor` — 立体声联动峰值压缩，`threshold` / `ratio` / `attack` / `release` / `knee` / `makeup` / `mix`。
- `master` — 主增益 `gain`（限幅器前）。
- `limiter` — 最终峰值限幅，`ceiling` / `release`。

每个模块有独立的 `enabled` 开关；整个效果链也有总开关（`!fx on/off`）。
全部关闭时输出逐字节直通，不做任何处理。

混响尾音排空：没有音乐播放（例如 TTS 播报结束）时管线会暂停，插件会按 20ms 节奏
主动喂入静音块让混响自然收尾，直到尾音低于听阈或达到 20 秒安全上限；音乐播放期间
管线持续出块，由正常流程处理，不会额外插入。切歌/重置时尾音会被立即清空。

## 接入方式

单文件 `.cs` 插件，仿 `AdaptiveVolumeEqualizer` 的做法：

- 在 `Initialize()` 中沿 `StallCheckPipe → …` 走到 `EncoderPipe`，把效果链插在
  `EncoderPipe` 之前。因此无论 AVE 先加载还是后加载，效果器都在 AVE 下游。
- `Dispose()` 时把上游的 `OutStream` 接回 `EncoderPipe`。
- 订阅 `PlayManager.BeforeResourceStarted`，换歌时清空混响尾音、滤波器与动态状态。
- 输入固定为 48000 Hz / 立体声 / 16-bit LE PCM（与 `EncoderPipe` 的 `OpusMusic` 输入一致）。
  跨 `Write` 的不足一帧字节会缓存拼帧，不会导致左右声道错位。
- 音频线程不分配、不拿锁：参数以 `volatile` 字段共享，指令线程修改后递增版本号，
  音频线程在块边界按需重算 EQ 系数。

## 指令

聊天：`!fx ...`（权限 `cmd.fx`）。控制通道/沙箱：`ts3ab-ctl fx ...`。

| 指令 | 作用 |
| --- | --- |
| `fx` | 查看状态（总开关、当前预设、各模块开关） |
| `fx help` | 帮助 |
| `fx on` / `fx off` / `fx toggle` | 总开关 |
| `fx preset` | 列出预设 |
| `fx preset <name>` | 应用预设（见下） |
| `fx reset` | 恢复默认参数：全部效果关闭，参数回到出厂值 |
| `fx params [module]` | 列出全部或某个模块的参数：当前值、范围、默认值、说明 |
| `fx get <module> <param>` | 读取参数 |
| `fx set <module> <param> <value>` | 设置参数 |
| `fx <module> <param> <value>` | 设置参数的简写 |
| `fx <module> <param>` | 读取参数的简写 |
| `fx <module> enabled on\|off` | 开关单个模块 |
| `fx <module>.<param> <value>` | 点号键简写 |

数值支持常见单位后缀（`dB`、`Hz`、`ms`、`x`），频率支持 `k`/`kHz`；
枚举可填名字或序号；开关可填 `on/off/true/false/1/0/开/关`。超出范围会报错并给出范围。
设置某个模块的参数时，如果该模块尚未开启（例如先执行了 `fx set pitch semitones -5`），
会自动把它打开，并清空该模块的缓冲状态；要关闭必须显式执行 `fx <module> enabled off`
或 `fx reset`。

## 预设

| 名称 | 别名 | 说明 |
| --- | --- | --- |
| `default` | `flat` / `off` / `默认` | 全部效果关闭（等同 `fx reset`） |
| `parking` | `garage` / `地下停车场` / `停车场` | 大空间长尾混响 + 去浑浊/高频衰减 |
| `deep` | `low` / `低沉` / `低音` | 整体降调 5 个半音 |
| `sharp` | `high` / `尖锐` / `高音` | 整体升调 5 个半音 |
| `loudness` | `loudnesswar` / `响度战争` | 重压缩 + 并行失真 + 推满限幅 |
| `russian` | `russianmic` / `炸麦` / `俄罗斯炸麦` | 强低频 + fold 折叠失真（驱动 36 dB）+ 中频挖空 + 重压缩 + 主增益 + 限幅 |

预设只是参数的起点：应用后可直接用 `fx set` 继续逐项调整。一旦手工改过参数，
状态里的预设名显示为 `custom`。

## 给 AI 使用

沙箱内的 codewhale 通过 `ts3ab-ctl`（ChatBridge 本地控制通道）直接调用同一套 `fx` 指令：

```bash
ts3ab-ctl fx params              # 先看所有参数、范围、默认值与说明
ts3ab-ctl fx preset 地下停车场
ts3ab-ctl fx set reverb.roomsize 0.95
ts3ab-ctl fx set eq.band2.gain 4.5
ts3ab-ctl fx preset deep         # 低沉（-5 半音），或 sharp（+5 半音）
ts3ab-ctl fx set pitch.semitones -4
ts3ab-ctl fx reset               # 恢复默认
```

- 控制通道把参数按字面量直接交给 `CommandManager`，不拼接成 `!fx ...` 字符串解析，
  避免参数值里的括号/命令符被当成嵌套命令。
- 聊天命令 `!fx` 需要在 `rights.toml` 中授予 `cmd.fx`；控制通道使用内部可信上下文，
  与现有 `volume` / `say` 等控制命令一致。

## 参数持久化

所有参数、模块开关、总开关与最近预设名保存在插件目录的
`AudioEffects.settings.json`。每次修改指令成功后立即写盘（临时文件 + 替换），
下次启动自动恢复；文件不存在或损坏时回到默认配置（全部效果关闭）。

## 部署

把 `AudioEffectsPlugin.cs` 复制到运行时的插件目录（当前配置为
`TS3AudioBot/bin/Release/netcoreapp3.1/plugin/`），在聊天或插件管理里
`!plugin load AudioEffectsPlugin.cs` 加载，或者重启 bot 自动加载。

编译期校验：

```bash
cd PluginSources/AudioEffects
dotnet build verify.csproj
```
