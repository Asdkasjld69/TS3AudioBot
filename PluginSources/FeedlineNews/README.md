# FeedlineNews — TS3AudioBot 新闻语音轨道

独立的“新闻音频轨”：接收 feedline 的出站 webhook，把新条目标题按入队顺序用
百炼流式 TTS（WebSocket 双向流，`qwen-audio-3.1-tts-flash`，与 ChatBridge 同一模型、音色与凭据）朗读，并并入现有混音管线。

## 上下游与现有 TTS 轨一致

| 阶段 | ChatBridge TTS 轨 | FeedlineNews 新闻轨 |
| --- | --- | --- |
| 上游合成 | 百炼流式 TTS（WebSocket，24kHz/16bit/单声道 PCM） | 同一模型与凭据，同为 WebSocket 流式 |
| 转码 | ffmpeg → 48kHz / 16bit / 立体声 s16le | ffmpeg → 同样参数 |
| 音源 | 非阻塞 `TtsSource`（后台预读环队，Read 空则返回 0） | 同构 `NewsSource` |
| 下游 | `Player.MergePipe` 与音乐逐样本混音 → TimePipe → EncoderPipe → 目标 | 同一条链 |
| 音乐让位 | `Player.HoldMusicDucked`（0.25） | 同，共用 holder 计数 |
| 音量 | `ChatBridge.settings.json` 的 `TtsVolume`（`tts volume` / `!ttsvolume`） | 每次播报前读取**同一份** `TtsVolume` |

两条轨可以同时说话：`Player` 按 holder 维护 duck 与 TimePipe 持有计数，
任一条结束都不会把另一条的声音或音乐压低状态顶掉。

## 配置

插件目录下的 `FeedlineNews.settings.json`（缺失字段用默认值）：

```json
{
  "Listen": "127.0.0.1:9000",
  "Path": "/feedline-hook",
  "Token": "",
  "Voice": "loongstella_v3.1",
  "DuckMusicFactor": 0.25,
  "CueSpeechDuckFactor": 0.25,
  "MaxQueue": 50,
  "MaxTitleChars": 200,
  "TimeSlots": [
    {
      "Name": "morning",
      "StartTime": "06:00",
      "EndTime": "12:00",
      "Voice": "longanzhi_v3.1",
      "CueSets": [
        {
          "Name": "BreakingNewsBrief",
          "Intro": "/mystorage/audio/Breaking_News_Brief_intro.mp3",
          "Loop": "/mystorage/audio/Breaking_News_Brief_loop.mp3",
          "Outro": "/mystorage/audio/Breaking_News_Brief_outro.mp3"
        }
      ]
    },
    {
      "Name": "midday",
      "StartTime": "12:00",
      "EndTime": "18:00",
      "CueSets": [
        {
          "Name": "BreezyBulletin",
          "Intro": "/mystorage/audio/Breezy_Bulletin_intro.mp3",
          "Loop": "/mystorage/audio/Breezy_Bulletin_loop.mp3",
          "Outro": "/mystorage/audio/Breezy_Bulletin_outro.mp3"
        }
      ]
    },
    {
      "Name": "evening",
      "StartTime": "18:00",
      "EndTime": "00:00",
      "Voice": "longanzhi_v3.1",
      "CueSets": [
        {
          "Name": "NightNewsBrief",
          "Intro": "/mystorage/audio/Night_News_Brief_intro.mp3",
          "Loop": "/mystorage/audio/Night_News_Brief_loop.mp3",
          "Outro": "/mystorage/audio/Night_News_Brief_outro.mp3"
        }
      ]
    },
    {
      "Name": "night",
      "StartTime": "00:00",
      "EndTime": "06:00",
      "CueSets": [
        {
          "Name": "LateNewsBed",
          "Intro": "/mystorage/audio/Late_News_Bed_intro.mp3",
          "Loop": "/mystorage/audio/Late_News_Bed_loop.mp3",
          "Outro": "/mystorage/audio/Late_News_Bed_outro.mp3"
        }
      ]
    }
  ],
  "CueIntroDelaySeconds": 12.0
}
```

- 背景提示音按“时段 → 曲目组列表”两级管理：`TimeSlots` 里每个时段一段北京时间时间窗
  （`StartTime` / `EndTime`，`HH:mm`，支持跨午夜），以及 `CueSets` 曲目组列表；
  列表每项是一组 `Intro` / `Loop` / `Outro` 三段落。同一时段内有多组曲目时，
  该时段的每一场播报按数组顺序循环取下一组（1 → 2 → … → 1），下标仅存内存，重启后从第一组开始。
  每场播报开始时按当前北京时间选时段（没有时间窗的时段作为全天默认），无法命中时退回第一个时段。
  当前默认四时段（北京时间）：
  - `06:00–12:00` `morning`：`BreakingNewsBrief`（原早间曲目）
  - `12:00–18:00` `midday`：`BreezyBulletin`（新增曲目）
  - `18:00–24:00` `evening`：`NightNewsBrief`（原晚间曲目）
  - `24:00–06:00` `night`：`LateNewsBed`（`/mystorage/audio/Late_News_Bed_{intro,loop,outro}.mp3`）
- 每次触发新闻播报时先播片头，`CueIntroDelaySeconds`（默认 12 秒）后开始朗读第一条；
  朗读内容比片头长则随后接入循环；最后一条朗读结束前约 0.5 秒不等循环点，直接与片尾做 0.5 秒
  交叉淡入；若朗读在片头内就结束，则片头播完直接接片尾（不循环）。提示音在每场播报时
  用 ffmpeg 现解码成 48kHz/16bit/立体声 PCM（Intro/Loop/Outro 一组），播完即释放，
  不跨播报常驻内存；与音乐及 TTS 共享同一份 `TtsVolume` 音量，
  同样压低音乐；提示音文件缺失时仅记 WARN，朗读照常进行。

- 运行时增删曲组：聊天命令 `!newscue`（或 `ts3ab-ctl newscue`，经 ChatBridge 控制通道同一条插件命令）
  - `!newscue` / `!newscue list [slot]`：查看各时段曲组与下一场将使用的曲组
  - `!newscue add <slot> <name> <intro> <loop> <outro>`：向时段追加一组，三个音频路径须为已存在文件
  - `!newscue remove <slot> <name|序号>`：按名称或 1 起始序号删除一组（至少保留一组）
  - `!newscue voice <slot> <loongstella|longanzhi|inherit>`：设置该时段的朗读音色（loongstella 女声 / longanzhi 龙安智男声 / inherit 继承全局 `Voice`）
  每次修改立即写回 `FeedlineNews.settings.json`（临时文件 + 替换），重启后仍保留；
  权限项为 `cmd.newscue`（已列在 `rights.toml` 的 Playing 规则中）。
- 音色按时段：`TimeSlots[].Voice` 非空时优先于全局 `Voice`；默认时段音色：
  `morning` 男声 `longanzhi`、`evening` 男声 `longanzhi`、`midday`/`night` 继承全局（`loongstella`）。
- `Token` 为空时，自动从 `/etc/feedline/config.json` 里指向本监听地址的 hook
  的 `X-Bot-Token` 请求头继承 token。
- `Voice` 为百炼 TTS 音色：`loongstella`（女声，默认，`loongstella_v3.1`）或
  `longanzhi`（龙安智男声，`longanzhi_v3.1`），也接受 female/male/女/男 以及旧别名
  `stella`/`tide`；未知音色降级为默认音色。不再使用本地模型，旧的
  `EspeakPath` / `Speed` 字段被忽略。
- API key 解析与 ChatBridge 相同：优先环境变量 `BAILIAN_API_KEY`（或 `DASHSCOPE_API_KEY`），
  否则读 `/var/lib/ts3ab-codewhale/.bailian/config.json` 的 `api_key`；workspace 取自
  同文件的 `workspace_id`（缺失时用默认业务空间）。

## 行为

- 只处理 `event=items.new`；feedlined 每轮轮询把全部未禁用信源的新条目混排成一批
  （顶层 `source` 为 `{id:"all", name:"全部"}`，条目自带 `source_name`/`source_id`），
  插件对批内条目按 `ts` 从旧到新（升序）稳定排序后入队，单消费者严格 FIFO 播报；
  条目来源名优先取 item 的 `source_name`，缺失时回退顶层 `source.name`。
- 队列满（默认 50）时保留**最新**的、丢弃**最旧**的：现有队列与新批合并后按 `ts` 从旧到新排序，
  超出容量就丢掉排序最前（最旧）的条目，队内始终保留最新的一批；留下的条目仍按从旧到新朗读。
  丢弃的条目记 WARN，不阻塞 webhook 响应。
- bot 当前不发送语音（`IVoiceTarget` 非 Active）、音乐被用户暂停、或 bot 当前所在频道里没有其他普通用户时跳过本条，避免覆盖用户意图或在无人频道空播。频道用户检查读 `Book.Clients`（排除自己和 ServerQuery 客户端），读取失败时保守跳过。这些检查在开启播报会话前执行，不符合时丢弃当前队列里的条目（逐条记 INFO）。
- 播报以“会话”为单位：队列里出现新条目时开启一场播报会话（片头 → 12 秒后开始朗读 →
  循环 → 片尾），队列彻底清空后才收尾；会话期间新到的条目会按队列顺序追加到同一场播报里。
- 播报期间音乐压低到 `DuckMusicFactor`，压低与恢复都是 0.5 秒线性渐变（与 ChatBridge 同步）。
- 人声朗读期间，背景提示音（片头/循环/片尾）同样压低到 `CueSpeechDuckFactor`（默认 0.25），
  否则提示音会盖过朗读；人声开始时用 0.5 秒线性渐变压低，最后一条朗读结束时随交叉淡入同步用 0.5 秒线性恢复到原音量。
- 提示音的片头→循环、循环→片尾切换都做 0.5 秒交叉淡入衔接；循环自身的循环点保持无缝，不做过渡。
- 识别 WAV 头估算时长；播报受 `audio 时长 + 30s` 超时保护，停用时立即杀进程清理临时文件。
- 音源被外部移出混音（如 bot 独自过久 `StopTransientSources`）时，播报会话会在下一轮检查中止。

## 部署

```bash
install -o teamspeak -g teamspeak -m 644 PluginSources/FeedlineNews/FeedlineNewsPlugin.cs \
  TS3AudioBot/bin/Release/netcoreapp3.1/plugin/FeedlineNewsPlugin.cs
# 可选：写入 plugin/FeedlineNews.settings.json
systemctl restart ts3audiobot.service
```

合成走百炼流式 TTS（`wss://{workspace}.cn-beijing.maas.aliyuncs.com/api-ws/v1/inference`），不再需要本地 TTS
模型或 `/mystorage/tts`。旧本地的 moss / piper 文件已清理。
