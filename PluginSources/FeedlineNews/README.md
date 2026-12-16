# FeedlineNews — TS3AudioBot 新闻语音轨道

独立的“新闻音频轨”：接收 feedline 的出站 webhook，把新条目标题按入队顺序用本地
多语言神经 TTS（Piper，部署在 `/mystorage/tts`）朗读，并并入现有混音管线。

## 上下游与现有 TTS 轨一致

| 阶段 | ChatBridge TTS 轨 | FeedlineNews 新闻轨 |
| --- | --- | --- |
| 上游合成 | DeepSeek `/v1/tools/tts` → PCM | `/mystorage/tts/bin/tts-piper`（Piper 神经 TTS）→ WAV |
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
  "EspeakPath": "/mystorage/tts/bin/tts-piper",
  "Speed": 165,
  "DuckMusicFactor": 0.25,
  "MaxQueue": 50,
  "MaxTitleChars": 200
}
```

- `Token` 为空时，自动从 `/etc/feedline/config.json` 里指向本监听地址的 hook
  的 `X-Bot-Token` 请求头继承 token。
- `EspeakPath` 指向 `/mystorage/tts/bin/tts-piper`（Piper 神经 TTS，venv 与模型都在
  `/mystorage/tts` 内自包含运行）；字段名沿用旧名（历史兼容）。
- 语音选择按 `source.lang`：`zh` → `cmn`（zh_CN-chaowen-medium），`en` → `en-us`
  （en_US-lessac-medium），其余语言码（de/fr/es/ru/ko/it/pt/en-gb…）由 `tts-piper`
  映射到对应 Piper 模型；未知语言合成失败时回退到按标题 CJK 判断的默认语音。

## 行为

- 只处理 `event=items.new`；同一批新条目按 `ts` 从旧到新（升序）入队，单消费者严格 FIFO 播报
  （feedlined 在发 `items.new` 前已按 ts 升序排序，插件入队前再按 ts 稳定排序兜底）。
- 队列满（默认 50）时保留**最新**的、丢弃**最旧**的：现有队列与新批合并后按 `ts` 从旧到新排序，
  超出容量就丢掉排序最前（最旧）的条目，队内始终保留最新的一批；留下的条目仍按从旧到新朗读。
  丢弃的条目记 WARN，不阻塞 webhook 响应。
- bot 当前不发送语音（`IVoiceTarget` 非 Active）或音乐被用户暂停时跳过本条，避免覆盖用户意图。
- 播报期间音乐压低到 `DuckMusicFactor`，结束后与 ChatBridge 一样 0.5 秒淡入恢复。
- 识别 WAV 头估算时长；播报受 `audio 时长 + 30s` 超时保护，停用时立即杀进程清理临时文件。

## 部署

```bash
install -o teamspeak -g teamspeak -m 644 PluginSources/FeedlineNews/FeedlineNewsPlugin.cs \
  TS3AudioBot/bin/Release/netcoreapp3.1/plugin/FeedlineNewsPlugin.cs
# 可选：写入 plugin/FeedlineNews.settings.json
systemctl restart ts3audiobot.service
```

本地 TTS（Piper）部署在 `/mystorage/tts`：

```
/mystorage/tts/bin/tts-piper        启动器（走 Piper venv）
/mystorage/tts/venv/                piper-tts 1.9.1 + onnxruntime 1.20.1
/mystorage/tts/models/              Piper 语音模型（zh_CN-chaowen、en_US-lessac/ryan、
                                    en_GB-alba、de、fr、es、ru、ko、it、pt）
```

验证：

```bash
printf 'IT之家：OpenAI 发布新模型' | /mystorage/tts/bin/tts-piper -v cmn -s 165 --stdin -w /tmp/t.wav
```
