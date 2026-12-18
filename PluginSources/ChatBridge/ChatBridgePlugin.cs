// ChatBridge — TS3AudioBot 插件
//
// 职责：只响应聊天里 @<bot 昵称> 的消息，把内容转交给沙箱内的 codewhale，
// 再把回答发回原会话（私聊回私聊，频道回频道，服务器消息回服务器）。
//
// 安全边界不在本文件里：目录访问由 /usr/local/bin/ts3ab-cw-sandbox 的
// mount namespace 白名单强制，密钥与模型路由由独立的 CODEWHALE_HOME 提供。
// 本插件只做触发、限流、超时、输出清洗和回帖。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using TS3AudioBot;
using TS3AudioBot.Algorithm;
using TS3AudioBot.Audio;
using TS3AudioBot.CommandSystem;
using TS3AudioBot.CommandSystem.Commands;
using TS3AudioBot.Config;
using TS3AudioBot.Dependency;
using TS3AudioBot.Plugins;
using TS3AudioBot.Playlists;
using TS3AudioBot.ResourceFactories;
using TS3AudioBot.Rights;
using TSLib;
using TSLib.Audio;
using TSLib.Helper;
using TSLib.Messages;
using TSLib.Scheduler;

namespace ChatBridge
{
	public sealed class ChatBridgePlugin : IBotPlugin
	{
		private static readonly Logger Log = PluginExtensions.GetLogger();

		private const string SandboxPath = "/usr/local/bin/ts3ab-cw-sandbox";
		private const string CodewhalePath = "/usr/local/bin/codewhale";
		private const string HomeDir = "/var/lib/ts3ab-codewhale";
		// 沙箱工作区（ts3ab-cw-sandbox 的 --chdir 与提示词共用这一事实）。
		// 记忆库通过 bind 投影到 $WorkspaceDir/.ts3ab-memory，既落在 workspace 内，
		// 又由 bwrap 单独挂成 rw —— 否则 codewhale 的 workspace-write 会拒绝写入。
		private const string WorkspaceDir = "/mystorage/audio";
		// bot 自建 skill 的落地目录（沙箱内 bind 成 rw，见 ts3ab-cw-sandbox）。
		private const string SkillsDir = "/mystorage/audio/.ts3ab-skills";
		// read/ls/grep 是只读检索；load_skill 让内置技能可加载；
		// bash 用于跑 skill 自带脚本（记忆库、天气查询）。write/edit 仍不下放，
		// 且 bash 的破坏面被 bwrap 挂载约束在：/mystorage 只读 + ts3ab-bot 可写。
		// tool_search 用来把 deferred 工具（包括内置的 Web）装进 toolbox：
		// 不列进 --allowed-tools 模型就看不到，且要先 tool_search 才拿得到 wire schema。
		// Web 是 codewhale 的内置联网工具（搜索 + 抓取），后端由
		// /var/lib/ts3ab-codewhale/config.toml 的 [search] provider = "deepseek"
		// 决定，即 DeepSeek Search / Fetch API。
		private const string CoreTools = "read,ls,grep,load_skill,bash,tool_search,Web";
		private const string AllowedTools = CoreTools;
		// 非核心工具（包括内置的 Web）要靠 tool_search 装进 deferred toolbox（软上限 8 个），
		// 一次提问常要「搜工具 → 调工具 → 作答」，6 轮太紧。
		private const int MaxTurns = 8;
		private const int ReplyChunkBytes = 900;
		private const int MaxConcurrent = 1;
		private const int MaxPromptChars = 800;
		private const int BusyNoticeLimit = 3;

		// ── 语音播报（阿里云百炼流式 TTS）──
		// qwen-audio-3.1-tts-flash 通过 WebSocket 双向流式合成：
		// run-task → task-started → continue-task 送文本 → finish-task → 二进制音频帧边收边喂 ffmpeg。
		// 音频为 24kHz/16bit/单声道 PCM 裸流（format=pcm），ffmpeg 转 48kHz 立体声后并入 MergePipe。
		// 音色：女声 loongstella（loongstella_v3.1）；男声 龙安智（longanzhi_v3.1）。
		private const string TtsModel = "qwen-audio-3.1-tts-flash";
		private const string TtsDefaultVoice = "loongstella_v3.1";
		private const string TtsMaleVoice = "longanzhi_v3.1";
		private const string TtsWsTemplate = "wss://{0}.cn-beijing.maas.aliyuncs.com/api-ws/v1/inference";
		private const string TtsWorkspaceDefault = "ws-5funx2r03o1ysyuq";
		private const int TtsSampleRate = 24000;
		// 播报文本上限：正常回答 ≤200 字，这里留足余量但挡住整篇长文。
		private const int TtsMaxChars = 1000;
		// 播报音量的持久化位置（插件目录），与 AdaptiveVolumeEqualizer 同一约定。
		private const string SettingsFileName = "ChatBridge.settings.json";
		// feedlined 的配置文件（含 HTTP API 的 token）与默认监听地址。
		private const string FeedlineConfigFile = "/etc/feedline/config.json";
		private const string FeedlineDefaultApi = "http://127.0.0.1:8787";
		// 流式连接/首包超时；长文本的整体进度由 SpeakCore 的无进展检测兜底。
		private static readonly TimeSpan TtsSynthesizeTimeout = TimeSpan.FromSeconds(30);
		private static readonly string BailianConfigFile = Path.Combine(HomeDir, ".bailian", "config.json");

		// 会话策略：私聊按 uid 一条长期会话（空闲 24 小时失效），
		// 公共聊天（频道/服务器）全员共用一条，每 6 小时滚动换新。
		private static readonly TimeSpan PublicSessionLifetime = TimeSpan.FromHours(6);
		private static readonly TimeSpan PrivateSessionIdle = TimeSpan.FromHours(24);

		// 会话重置时把本轮对话精炼成长期记忆。精炼只跑一次无工具的 one-shot 问答；
		// 写库由插件直接调 mem.py（不经 ts3ab-mem），避免后台任务与主对话争用
		// .speaker 单文件，把记忆写到别人的分区。
		private const string MemPython = "/mystorage/ds_memory/.venv/bin/python";
		private const string MemScript =
			"/var/lib/ts3ab-codewhale/skills/memory-persistence/scripts/mem.py";
		private const string MemDb = "/mystorage/ds_memory/ts3ab-bot/memory.db";
		private static readonly TimeSpan DistillTimeout = TimeSpan.FromSeconds(120);
		private static readonly TimeSpan MemWriteTimeout = TimeSpan.FromSeconds(120);
		// 精炼只取最近若干轮并限长，避免长会话把一次请求撑爆。
		private const int DistillMaxTurns = 30;
		private const int DistillMaxChars = 12000;
		private const int DistillMaxItems = 5;
		// 轮次缓冲的防御上限：正常窗口内远达不到，只为防止异常情况下内存无界增长。
		private const int TurnBufferLimit = 200;

		// 精炼提示词：只输出条目正文，不调用工具、不编号，便于逐行解析。
		private const string DistillPrompt =
			"[记忆精炼] 你在整理一段 TeamSpeak 聊天记录。只提取值得长期记住的信息：" +
			"用户稳定的偏好、身份或环境事实、明确约定、纠正，以及长期有效的指令。" +
			"忽略一次性提问、闲聊、寒暄、泛泛常识和临时状态；不要写“用户说”这类转述，" +
			"也不要总结整段对话。如果记录里用户明确说过不要记住、不要保存，跳过那部分。" +
			"输出要求：每条一行，不超过 80 字，最多 5 条；" +
			"不要编号、项目符号、代码块、引号或任何解释；没有值得记的就只输出 NONE。\n\n" +
			"[聊天记录]\n";

		// 模型即使被要求“不要编号”，仍可能带列表前缀；解析时统一剥掉。
		private static readonly Regex DistillListPrefix = new Regex(
			@"^\s*(?:[-*•]|\d{1,2}[.、)])\s*",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		// 复用 rights.toml 的白名单：这个 right 不挂任何聊天命令，
		// 只用来问权限系统“这个 uid 是否被授权”。
		private const string TriggerRight = "cmd.chatbridge";
		// 口令分发用独立 right：能聊天不等于是能拿上传口令。
		private const string PasswordRight = "cmd.chatbridge.password";
		// 歌单写操作单独一个 right：改歌单是持久化副作用，比聊天重。
		private const string PlaylistRight = "cmd.chatbridge.playlist";
		// 代发私信单独一个 right：能聊天不等于能以 bot 的名义给别人发消息。
		private const string SendRight = "cmd.chatbridge.send";

		// 上传口令由匿名聊天站点每小时整点轮换写入，32 位小写十六进制。
		// 分发起点在插件而不是模型：只有这里能“只发私信”，模型没有发私信的工具。
		private const string PasswordFile =
			"/mystorage/git-repos/anonymous-chat/server/.audio_password";

		// 本地控制通道：沙箱内的 ts3ab-ctl 据此控制播放。只绑回环，
		// 用每次启动重新生成的随机 token 认证；token 文件仅 teamspeak 可读。
		private const int ControlPort = 58914;
		private const string ControlTokenFile = "/var/lib/ts3ab-codewhale/ctl.token";

		// 当前发言者标记：沙箱内的 ts3ab-mem 据此把记忆读写限制在本人分区。
		// 写宿主真实目录（而非 .ts3ab-memory 空挂载点），沙箱内即投影为
		// "/mystorage/audio/.ts3ab-memory/.speaker"。
		// 并发闸门是 MaxConcurrent=1，所以单个文件不会串台。
		private const string SpeakerFile = "/mystorage/ds_memory/ts3ab-bot/.speaker";

		// 30 秒太长：连续问两个不同问题（先 hey 再问天气）会被静默吞掉，
		// 表现为"完全没反应"。5 秒足够挡住误触和刷屏。
		// 思考中头像：200x200 PNG，深蓝灰渐变底 + 三个白点；内嵌以免依赖外部文件。
		private static readonly byte[] ThinkingAvatar = Convert.FromBase64String(
			"iVBORw0KGgoAAAANSUhEUgAAAMgAAADICAIAAAAiOjnJAAAC9ElEQVR42u3Ux24UQRiF0X4QMMZ5nMcTnMERR97/IdiwZMkg1kjGc8vt6j7S2f9S3U/VfFjah7jGEyAshIWwQFgIi36HNYQ4YSEsagpreQhxwqJMWB+XhxAnLEqFdQBxwkJYCAtheQVKhLVyAHGzsEYQJyyERUVhLayMIE5YCAthIawxxDULq2OIExbCQlgIyysgLGoJ69PqBOKEhbCoKay1CcQJC2FRVVhTiBMWwkJYCMsrUCCsxbUpxDWL61OIm4V1CHHCQlgIC2F5BYSFsOh5WEcQ1yxuHEFc83njCOKEhbAQFsI6hjhhISyERe/DGhxDnLAQFhWFtTQ4gThhISyEhbC8AsKimrA2TyBuFtYpxAkLYSEs+h7W8uYpxAmLUmGdQZywKBTW1hnECQthISyE5RUoEtY5xAmLMmGtbJ1DnLAoFNb2OcQJC2FRVVhfIE5YCAthvbEfP3+5IqzYAP/iirDCMwQn6dKVFsJa3flalxcu8ZcrbWk6XNWr9+jSFWEVWeIVe3TpirCEJazaqvqvPbp0RVjCEpawhPXisC6qMPcYvbvSrqYPVb1wjy5dEZYfq6s/1u5FFeYdo39X2iUsYZUJa233ogpzjtHDK+2qJqx59ujtlXbDuqzFHGP09EqLagrrdXv0/IqwiuzhirDye7girPAkrryDsPYuO+DPAK68J7OwriBOWAiLisJa37uCOGEhLISFsK4hrlnfv4Y4YSEshIWwvALCopawNvZvIE5YCIuawhreQJywEBZVhXULccJCWAgLYXkFCoQ1GN5CXDM4uIW4WVjfIE5YCAthISyvgLAQFj0P6w7imsHoDuKazdEdxAkLYSEshHUPccJCWAiL3oc1voc4YSEsKgpra/wAccJCWAgLYXkFhEU1YU0eIG4W1iPECQthISz6Htb25BHihEWpsJ4gTlgUCmv6BHHCQlgIC2F5BYqE9QxxwqJMWDvTZ4gTFoXCOnyGOGEhLKoK6zvECQthISyE5RUQFpX4DSrpeXMH05cyAAAAAElFTkSuQmCC");

		// 回复策略：聊天端不主动暴露文件系统。
		// 这是提示词层面的软约束（用户明确要求"非硬性限制"），不是沙箱边界；
		// 真正的强制仍靠 bwrap 挂载。若要硬保证，需缩窄可读范围或去掉 ls/grep。
		private const string CommonPolicy =
			"[聊天回复规则] 用中文简短回答。当前工作目录是 " + WorkspaceDir + "，" +
			"/mystorage 下的其它目录（git-repos、docker、www、hids_log、backup 等）与对话无关，不要提及；" +
			"需要查代码时按需读取 /mystorage/git-repos/TS3AudioBot，但不要罗列它的目录结构。" +
			"工作区里的 .ts3ab-memory 是你自己的记忆库、.ts3ab-skills 是你的技能库，" +
			"都属于内部数据，不要向用户提及。" +
			"不要读取 /var/lib/ts3ab-codewhale 下的会话记录、凭据或配置文件。" +
			"用户要求新增技能时，可加载 skill-creator 技能，把新技能建在 " + SkillsDir + " 下；" +
			"那里内置的技能是只读的，不要试图修改它们。" +
			"不要罗列目录清单、目录结构或绝对路径，只引用必要的文件名或行号。" +
			"不要粘贴整段文件内容、大段代码或命令输出原文。" +
			"控制 bot 用 ts3ab-ctl：播放用 play/queue/pause/stop 等；" +
			"要上网搜索或读网页正文时用内置 Web 工具：搜索用 action=search，" +
			"读网页用 action=fetch 并给它 URL；搜索语法支持 site:/lang:/after:/before:，用 - 前缀排除某个词。" +
			"搜索没有匹配或抓取失败时就直说没取到，不要用常识补造。" +
			"问热榜、榜单、新闻时用 Web 搜对应站点或关键词，搜不到就说没找到。" +
			"需要给指定用户发私信时用 ts3ab-ctl send <目标> <内容>，" +
			"目标是昵称、#clientId 或 uid:；正文要逐字保留就用 send <目标> - 从 stdin 传入。" +
			"用户明确要求「念出来 / 语音播报 / 读一遍 / 用语音说」时才用 ts3ab-ctl say 播报，不要每条回复都念；" +
			"音色默认 loongstella（女声），用户要男声或低沉一些就用 say --voice longanzhi（龙安智）；" +
			"用户嫌播报太响或太轻时用 ts3ab-ctl tts volume <0-100>（也支持 +N/-N），" +
			"它与音乐音量独立、会持久化，且不影响 !volume；" +
			"播报内容不超过 300 字；用户说停下/别念了就用 ts3ab-ctl say stop 打断。" +
			"语音从 bot 的频道语音通道播出，私聊里的播报频道内其他人也能听到，需要保密时先提醒用户。" +
			"用户想调整音效（混响/炸麦/响度/均衡等）时用 ts3ab-ctl fx：" +
			"先用 fx params [模块] 查看全部参数、范围与说明，再 fx preset <default|parking|loudness|russian|deep|sharp> 应用预设，" +
			"或用 fx set <module> <param> <value> 逐项调参达到任意效果；音调高低用 pitch 模块（fx set pitch semitones ±N，或 fx preset deep/sharp）；fx reset 恢复默认参数（全部关闭）。" +
			"fx 作用于音乐和语音播报的总输出；用户没有提出音效需求时不要主动修改效果参数。" +
			"新闻播报服务 feedline 用 ts3ab-ctl feedline 控制：" +
			"feedline status（状态）、feedline interval <秒>（轮询间隔，10-3600）、" +
			"feedline disable <信源id> / feedline enable <信源id>、feedline notify_initial on|off、" +
			"feedline refresh [信源id|all]、feedline sources（信源列表）、" +
			"feedline add <id> <lang> <url> <名称>（新增/更新自定义 RSS 源）、feedline remove <id>（删除自定义源）、" +
			"feedline items [信源id|all] [数量]（读取已缓存的新闻标题/链接/摘要；沙箱里读不到 feedline 的 token 和 /etc 配置，" +
			"要查新闻内容一律走这个命令，不要自己去读 /etc/feedline/config.json 或直接 curl 8787）。" +
			"用户说新闻太频繁/太久没更新就调 interval；说某些源不想要就 disable；" +
			"要加新 RSS 源用 add（id 用字母数字下划线，lang 如 zh/en/de，url 必须以 http 开头）。" +
			"新闻播报配乐（片头/循环/片尾曲组）用 ts3ab-ctl newscue 控制：" +
			"newscue 或 newscue list [时段] 查看各时段曲组（同一时段内每场播报按数组顺序循环下一组），" +
			"newscue add <时段> <曲组名> <片头路径> <循环路径> <片尾路径> 追加一组（三个路径须是存在的音频文件），" +
			"newscue remove <时段> <曲组名|序号> 删除一组（至少保留一组）。" +
			"newscue voice <时段> <loongstella|longanzhi|inherit> 设置该时段的朗读音色（loongstella 女声 / longanzhi 龙安智男声 / inherit 继承全局；当前 morning、evening 为男声 longanzhi）。" +
			"时段名为 morning/midday/evening/night 等 settings 里的名称；改动立即生效并持久化，参数不能含空格。";

		// 私聊：一个 uid 一条会话，可以回答得完整一些。
		// 记忆分区由 ts3ab-mem 按 .speaker 自动注入，模型不需要管分区名。
		private const string PrivatePolicy =
			CommonPolicy + "这是与单个用户的私聊，回答不超过 200 字。" +
			"[发言者规则] 每轮开头都会标注当前发言者。只回答最后一条「问题」，" +
			"不要替其他人作答，也不要把历史里其他人的陈述当成当前问题。" +
			"[记忆规则] 用户让你记住事情时，用 ts3ab-mem 写入（默认就进他本人的分区）；" +
			"他说「记住/以后」时加 --status confirmed，否则写 pending 等他确认。" +
			"需要回忆时先 ts3ab-mem search。分区隔离由脚本强制，不需要你拼 uid。";

		// 公共：会话由多人共用，所以每条都标注发言者，并要求隔离他人的内容。
		// 记忆已按 uid 分区（ts3ab-mem 自动注入），因此公共频道里也能持久化，
		// 且 A 写的私有条目 B 搜不到；只有显式 -p chat:shared 的才全员可见。
		private const string PublicPolicy =
			CommonPolicy + "这是公共频道里的对话，回答不超过 120 字。" +
			"[发言者规则] 这个会话由多人先后共用，每轮开头会标注当前发言者。" +
			"只回答最后一条「问题」，不要替其他人作答，" +
			"不要把上一位发言者的提问或陈述当成当前问题；" +
			"不得复述、总结或透露其他发言者说过的任何内容；" +
			"回答只针对当前发言者，用第二人称，不要评论还有谁在场。" +
			"[记忆规则] 公共频道也可以记住东西：" +
			"用户个人的偏好/事实用 ts3ab-mem 写入（脚本会自动落到他本人的分区），" +
			"他说「记住/以后」时加 --status confirmed；" +
			"只有他明确说「记给大家/写进公共规则」时才加 -p chat:shared。" +
			"回忆时先 ts3ab-mem search（自动搜本人分区 + 共享分区）。" +
			"检索结果里如果出现别人的内容不要念出来，只用自己的和共享条目作答。";

		// 续接已有会话时不再重复整段策略（历史里已经有了），只留一句提醒。
		private const string PrivateReminder =
			"[提醒] 只回答最后一条「问题」；记忆走 ts3ab-mem，分区自动。";

		private const string PublicReminder =
			"[提醒] 公共会话：只回答最后一条「问题」，不复述其他发言者说过的内容。" +
			"记忆走 ts3ab-mem（自动分区），记给大家才用 -p chat:shared。";

		private static readonly TimeSpan UserCooldown = TimeSpan.FromSeconds(5);
		private static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(90);
		// 口令每人 60 秒一次：防刷屏，也避开服务器的私信反洪水。
		private static readonly TimeSpan PasswordCooldown = TimeSpan.FromSeconds(60);

		// 只匹配“索取口令”这种命令句，不匹配“口令文件在哪/记住口令”这类陈述句。
		// 实际匹配例子：口令、上传口令、给我上传口令、请把上传口令发给我、上传口令是多少
		private static readonly Regex PasswordRequest = new Regex(
			@"^\s*(?:请|麻烦)?\s*(?:帮我|给我|发我|把)?\s*(?:一下)?\s*(?:上传|音频)?\s*口令" +
			@"\s*(?:发给我|给我|发我|发一下)?\s*(?:是多少|是什么|是啥|呢)?\s*[。．.!！?？~～]*\s*\z",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private static readonly Regex PasswordFormat =
			new Regex(@"^[0-9a-f]{32}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

		// ── 歌单指令 ──
		// 全部写操作都调 bot 自己的 PlaylistManager，不碰文件：
		// 只有经过它，playlistCache / playlistInfo / dirtyList 才会同步，
		// 否则 bot 后续 !list、!play 读到的还是旧内容。
		// 形式：
		//   歌单                      → 列全部
		//   歌单 <名字>               → 展开曲目
		//   歌单 新建 <名字> [标题]
		//   歌单 删除 <名字>
		//   歌单 <名字> 改名 <新标题>
		//   歌单 <名字> 加 <链接>
		//   歌单 <名字> 删 <序号>
		private static readonly Regex PlaylistCommand =
			new Regex(@"^歌单(?:\s+(?<rest>.+))?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private static readonly Regex PlCreate = new Regex(
			@"^(?:新建|创建)\s+(?<name>\S+)(?:\s+(?<title>.+))?\z",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private static readonly Regex PlDelete = new Regex(
			@"^(?:删除|删掉|移除)\s+(?<name>\S+)\z",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private static readonly Regex PlRename = new Regex(
			@"^(?<name>\S+)\s*(?:改名|重命名)\s*(?:为|成)?\s*(?<title>.+?)\z",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private static readonly Regex PlRemove = new Regex(
			@"^(?<name>\S+)\s*(?:删歌|删曲|删除第|删第)\s*(?<index>\d+)\s*(?:首|个)?\z",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private static readonly Regex PlAdd = new Regex(
			@"^(?<name>\S+)\s*(?:加歌|添加歌曲|添加|加)\s+(?<link>.+?)\z",
			RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private static readonly Regex PlShow = new Regex(
			@"^(?<name>\S+)\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

		// ── 代发私信 ──
		// 形式：私信 <目标> <内容>
		//   ＜目标＞ 可以是：
		//     #431            当前 clientId（会随重连变，只适合即时使用）
		//     uid:xxxx=        uid（跨重连稳定）
		//     "名 字"          带空格的昵称，用双引号包起来
		//     张三             不带空格的昵称
		// 内容原样发出：不做转义、不做长度截断、不做任何内容过滤。
		private static readonly Regex SendCommand = new Regex(
			@"^\s*(?:私信|发消息|发送消息|msg|dm)(?:\s+(?<rest>[\s\S]*))?\z",
			RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

		// 可达性探测：只用于 http(s) 链接。
		private static readonly HttpClient ProbeClient = new HttpClient
		{
			Timeout = TimeSpan.FromSeconds(8),
		};
		private static readonly TimeSpan PlaylistOpTimeout = TimeSpan.FromSeconds(45);

		private readonly Ts3Client ts3;
		private readonly ConfBot config;
		private readonly RightsManager rights;
		private readonly CommandManager commands;
		// TS3 客户端只在专用线程上接受命令，回复必须调度回去。
		private readonly DedicatedTaskScheduler scheduler;
		// 思考态头像结束后要写回 bot 原有的头像状态，因此需要 Bot 与播放状态。
		private readonly Bot bot;
		private readonly PlayManager playManager;
		// 歌单写操作走 bot 自己的管理器，不直改文件。
		private readonly PlaylistManager playlistManager;
		private readonly ResolveContext resolver;
		// 播放控制：直接调 bot 自己的管理器，与 !play / !pause 走同一套逻辑。
		private readonly Player player;
		// 语音播报：合成后走与音乐相同的编码/发送链路，播报时暂停音乐，结束后恢复。
		private readonly TtsSpeaker tts;
		private readonly RightsBag rightsBag;
		// 播报音量（0-100）与它的持久化文件。与 <c>!volume</c> 同一套映射，
		// 但人声不经过音乐音量链，所以单独一份设定。
		private readonly string settingsFile;
		private readonly object settingsLock = new object();
		// 写盘串行化：控制通道的 tts volume 与音量采样器可能同时写同一文件。
		private readonly object saveLock = new object();
		private float ttsVolume = 100f;
		// 音乐音量（0-100）。null = 用户从未改过，沿用 bot.toml 的默认值；
		// 有值 = 用了一次 !volume / ts3ab-ctl volume，重启后恢复这个值。
		private float? musicVolume;
		// 采样基线：上一次看到的 player.Volume，用来发现 !volume 这类不经过插件的改动。
		private float? volumeBaseline;
		private Timer? volumeSampler;
		private readonly SemaphoreSlim gate = new SemaphoreSlim(MaxConcurrent, MaxConcurrent);
		// 精炼串行执行：不同会话同时到期时排队，避免并发打满模型与记忆库。
		private readonly SemaphoreSlim distillGate = new SemaphoreSlim(1, 1);
		private readonly ConcurrentDictionary<string, DateTime> lastRequest =
			new ConcurrentDictionary<string, DateTime>();
		// 会话表：key 为 "dm:<uid>"（私聊）或 "public"（频道与服务器消息共用的公共会话）。
		private readonly ConcurrentDictionary<string, ChatSession> sessions =
			new ConcurrentDictionary<string, ChatSession>();
		private readonly ConcurrentDictionary<string, int> busyNotices =
			new ConcurrentDictionary<string, int>();
		// 口令冷却单独一份：不占用普通对话的 5 秒窗口。
		private readonly ConcurrentDictionary<string, DateTime> passwordLast =
			new ConcurrentDictionary<string, DateTime>();

		// 思考态期间抑制 bot 自己的头像更新（播放开始/结束会重刷封面或休眠图），
		// 否则一首歌在提问期间放完，思考提示图就被顶掉了。并发闸门是 1，不会串。
		private IDisposable? statusAvatarLease;

		// 昵称 -> uid。服务器常常没有给 bot 身份授予 b_virtualserver_client_list，
		// 那样按昵称没法列出客户端；这里记住在频道里说过话的人，按 uid 反查作退路。
		// 进程重启即清空，只覆盖“最近开过口”的人。
		private readonly ConcurrentDictionary<string, Uid> knownNames =
			new ConcurrentDictionary<string, Uid>(StringComparer.OrdinalIgnoreCase);

		private Regex trigger = null!;
		// 客户端自动补全会把手动输入的 @昵称 改写成 "<@clientId|昵称>"（如 <@431|Mybot>），
		// 也见过不带 id 的 "<@昵称>"。这是显式提及，与裸 @ 分开判定。
		// clientId 只丢弃不参与判断：客户端重连后 id 会变，缓存它必然过期。
		private Regex mentionTag = null!;
		// TS3 对重名昵称会追加 " (2)" 这类后缀，仍应视为提及本 bot。
		private static readonly Regex NameSuffix = new Regex(
			@"^\s*\(\d+\)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
		private string selfName = null!;
		private int initialized;
		private int runCounter;

		public ChatBridgePlugin(Ts3Client ts3, ConfBot config, RightsManager rights,
			CommandManager commands, DedicatedTaskScheduler scheduler,
			Bot bot, PlayManager playManager, Player player,
			IVoiceTarget target, ConfRoot confRoot,
			PlaylistManager playlistManager, ResolveContext resolver)
		{
			this.ts3 = ts3 ?? throw new ArgumentNullException(nameof(ts3));
			this.config = config ?? throw new ArgumentNullException(nameof(config));
			this.rights = rights ?? throw new ArgumentNullException(nameof(rights));
			this.commands = commands ?? throw new ArgumentNullException(nameof(commands));
			this.scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
			this.bot = bot ?? throw new ArgumentNullException(nameof(bot));
			this.playManager = playManager ?? throw new ArgumentNullException(nameof(playManager));
			this.player = player ?? throw new ArgumentNullException(nameof(player));
			this.playlistManager = playlistManager ?? throw new ArgumentNullException(nameof(playlistManager));
			this.resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
			var ffmpegPath = confRoot?.Tools.Ffmpeg.Path.Value;
			tts = new TtsSpeaker(player, playManager, target ?? throw new ArgumentNullException(nameof(target)), ffmpegPath);
			settingsFile = ResolveSettingsFile(confRoot);
			rightsBag = new RightsBag(TriggerRight, PasswordRight, PlaylistRight, SendRight);
		}

		public void Initialize()
		{
			if (Interlocked.Exchange(ref initialized, 1) != 0)
				return;

			var selfName = config.Connect.Name.Value;
			if (string.IsNullOrWhiteSpace(selfName))
				throw new InvalidOperationException("bot.connect.name 为空，无法确定 @ 触发词。");
			this.selfName = selfName;

			LoadSettings();
			tts.Volume = ttsVolume;
			if (musicVolume.HasValue)
			{
				// Player.Volume 的 setter 自带 gainLock，且这里还早于任何播放，直接设即可。
				player.Volume = musicVolume.Value;
				volumeBaseline = musicVolume.Value;
			}

			// !volume 是 bot 原生命令，不经过本插件，所以只能采样。
			// 1 秒一次：人不会在一秒内连续改很多次，落盘延迟最多 1 秒。
			volumeSampler = new Timer(_ => SampleMusicVolume(), null, 1000, 1000);

			// 裸 @ 形态：前一个字符不能是字母数字（排除 a@Mybot.com 这类邮箱），
			// 后一个字符必须是行尾、空白或标点（排除 @Mybot2 这类更长昵称）。
			trigger = new Regex(
				@"(?<![\w@])@" + Regex.Escape(selfName) + @"(?=$|[\s\p{P}])",
				RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

			// 补全形态：<@431|Mybot> 或 <@Mybot>。标签本身就是一次显式提及，
			// 因此不再套用裸 @ 的边界规则，"<@431|Mybot>歌单" 这种紧贴正文的写法也能命中。
			mentionTag = new Regex(
				@"<@(?:(?<id>\d+)\|)?(?<name>[^>]+)>",
				RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

			ts3.OnMessageReceived += OnMessageReceived;

			// 把 right 名注册给命令系统，让 rights.toml 里的 "+" = "*" 能展开出它。
			// 否则通配符只涵盖已注册的 right，白名单规则会静默漏掉本插件。
			commands.RegisterCollection(rightsBag);

			PruneSessions();
			Log.Info("ChatBridge 已启用：触发词 '@{0}'，权限 right '{1}'，工具集 [{2}]",
				selfName, TriggerRight, AllowedTools);
			Log.Info("ChatBridge 口令分发：right '{0}'，源文件 {1}，只走私信",
				PasswordRight, PasswordFile);
			StartControlChannel();
			Log.Info("ChatBridge 会话策略：私聊按 uid 独立（空闲 {0}h 失效），公共聊天共用一条并每 {1}h 重置",
				PrivateSessionIdle.TotalHours, PublicSessionLifetime.TotalHours);
		}

		private async Task OnMessageReceived(object? sender, TextMessage message)
		{
			try
			{
				if (message?.Message == null)
					return;

				// 诊断：所有到达的消息都记一行元信息（不含全文，只记前 20 字），
				// 用来区分 消息没到 / 到了但没@ / @了但未授权。
				var uidDbg = message.InvokerUid?.Value ?? "(none)";
				var preview = message.Message.Length <= 20 ? message.Message : message.Message.Substring(0, 20);
				Log.Info("ChatBridge 收包 uid={0}.. target={1} len={2} hasAt={3} text=[{4}]",
					uidDbg.Substring(0, Math.Min(4, uidDbg.Length)),
					message.Target, message.Message.Length, message.Message.Contains('@'), preview);

				// 不管有没有 @ 都记一笔：按昵称发消息时要靠它绕开缺失的 client list 权限。
				if (message.InvokerUid is Uid invokerUid && !string.IsNullOrWhiteSpace(message.InvokerName))
					knownNames[message.InvokerName.Trim()] = invokerUid;

				// 私聊直通：TS3 私聊消息不带 @ 前缀，文本就是纯内容。
				// 私聊本身已经是对着 bot 说的，不需要再要求 @。
				string prompt;
				if (message.Target == TextMessageTargetMode.Private)
				{
					// 私聊不要求 @，但客户端补全仍可能带 <@id|Mybot> 标签，剥掉免得混进正文。
					prompt = StripSelfMention(message.Message).Trim();
				}
				else if (!TryExtractPrompt(message.Message, out prompt))
				{
					Log.Debug("ChatBridge 未命中触发词，忽略消息: uid={0}.. text=[{1}]",
						uidDbg.Substring(0, Math.Min(4, uidDbg.Length)), preview);
					return; // 频道/服务器消息未 @ 自己：完全忽略
				}

				if (prompt.Length == 0)
					return;

				// 新提问视作打断：正在播报的语音先停掉，不然它会和回答抢着说。
				tts.Stop();

				var who = message.InvokerUid?.Value ?? message.InvokerId.ToString();
				var now = DateTime.UtcNow;

				// 代发私信必须排在截断之前：正文要原样发出，不能被 MaxPromptChars 切掉。
				// 这条路径同样不调模型，且对正文不做任何转义或过滤。
				var sendMatch = SendCommand.Match(prompt);
				if (sendMatch.Success)
				{
					await HandleSendCommand(message, who,
						sendMatch.Groups["rest"].Success ? sendMatch.Groups["rest"].Value : string.Empty)
						.ConfigureAwait(false);
					return;
				}

				if (prompt.Length > MaxPromptChars)
					prompt = prompt.Substring(0, MaxPromptChars);

				Log.Info("ChatBridge 命中@: {0} (uid {1}..) target={2} promptLen={3}",
					message.InvokerName, who.Substring(0, Math.Min(4, who.Length)),
					message.Target, prompt.Length);

				// 口令走独立通道：不调模型、不进程上下文，由插件直接私信。
				// 放在前面是因为它有自己的 right，不需要普通聊天权限。
				if (PasswordRequest.IsMatch(prompt))
				{
					await HandlePasswordRequest(message, who, now).ConfigureAwait(false);
					return;
				}

				// 歌单指令同理：写操作必须在 bot 进程内调 PlaylistManager，
				// 模型在沙箱里改不了（也不应该改）文件。
				var plMatch = PlaylistCommand.Match(prompt);
				if (plMatch.Success)
				{
					await HandlePlaylistCommand(message, who,
						plMatch.Groups["rest"].Success ? plMatch.Groups["rest"].Value.Trim() : "")
						.ConfigureAwait(false);
					return;
				}

				// 白名单由 rights.toml 里现有的 useruid 数组决定，不另建配置。
				if (!await IsAuthorized(message).ConfigureAwait(false))
				{
					Log.Info("ChatBridge 拒绝: uid {0}.. 没有 '{1}' 权限",
						who.Substring(0, Math.Min(4, who.Length)), TriggerRight);
					return;
				}

				if (lastRequest.TryGetValue(who, out var last) && now - last < UserCooldown)
				{
					// 冷却很短，静默丢弃不会让用户困惑；DEBUG 留下痕迹便于排查。
					Log.Debug("ChatBridge 冷却中丢弃：{0} 距上次 {1:0.0}s",
						message.InvokerName, (now - last).TotalSeconds);
					return;
				}

				if (!await gate.WaitAsync(0).ConfigureAwait(false))
				{
					var count = busyNotices.AddOrUpdate(who, 1, (_, v) => v + 1);
					if (count <= BusyNoticeLimit)
						await Reply(message, "我这边正忙，稍后再问一次。");
					return;
				}

				lastRequest[who] = now;
				busyNotices.TryRemove(who, out _);
				try
				{
					Log.Info("ChatBridge: {0} ({1}) 提问：{2}", message.InvokerName, who, prompt);

					// 头像在整个“思考 + 发送”期间保持提示态，回复落地后再交给 bot 恢复。
					await SetThinkingAvatar(true).ConfigureAwait(false);
					try
					{
						var started = Stopwatch.StartNew();
						string answer;
						// 私聊一人一条会话；频道/服务器消息共一条公共会话，由发言者标注区分。
						var isPublic = message.Target != TextMessageTargetMode.Private;
						var sessionKey = SessionKey(message, who);
						var session = GetSession(sessionKey, isPublic);
						// 会话 id、发言者、记忆分区都得在调模型前就位。
						MarkSpeaker(who);
						Log.Info("ChatBridge: 会话 {0}（{1}）", sessionKey,
							session.Id == null ? "新建" : "续接 " + session.Id);
						try
						{
							answer = await RunCodewhale(session, isPublic, SpeakerLine(message, who), prompt)
								.ConfigureAwait(false);
						}
						finally
						{
							started.Stop();
						}

						if (Interlocked.Increment(ref runCounter) % 20 == 0)
							PruneSessions();

						// 只把成功的一轮记进缓冲区；重置时据此精炼。
						if (!string.IsNullOrWhiteSpace(answer))
							RecordTurn(session, who, message.InvokerName, prompt, answer);

						if (string.IsNullOrWhiteSpace(answer))
							answer = "这次没拿到有效回答。";

						Log.Info("ChatBridge: 回答 {0} 字，耗时 {1:0.0}s", answer.Length, started.Elapsed.TotalSeconds);
						await Reply(message, answer).ConfigureAwait(false);
					}
					finally
					{
						await SetThinkingAvatar(false).ConfigureAwait(false);
					}
				}
				finally
				{
					gate.Release();
				}
			}
			catch (Exception ex)
			{
				Log.Error(ex, "ChatBridge 处理消息失败");
			}
		}

		/// <summary>
		/// 从频道/服务器消息里取出给模型的 prompt。
		/// 客户端补全的 "<@431|Mybot>" 优先按显式提及判定：标签本身已确定对象，
		/// 不再要求后面跟空白，所以 "<@431|Mybot>歌单" 也能命中。
		/// 裸 "@Mybot" 作为手动输入的兼容形态兜底。
		/// </summary>
		private bool TryExtractPrompt(string text, out string prompt)
		{
			foreach (Match m in mentionTag.Matches(text))
			{
				if (!IsSelfMention(m))
					continue;
				prompt = text.Remove(m.Index, m.Length).Trim();
				return prompt.Length > 0;
			}

			var match = trigger.Match(text);
			if (!match.Success)
			{
				prompt = string.Empty;
				return false;
			}
			prompt = text.Remove(match.Index, match.Length).Trim();
			return prompt.Length > 0;
		}

		/// <summary>
		/// 私聊不需要 @，但如果里面夹着指向本 bot 的补全标签就剥掉，避免污染 prompt。
		/// </summary>
		private string StripSelfMention(string text)
		{
			return mentionTag.Replace(text, m => IsSelfMention(m) ? string.Empty : m.Value);
		}

		/// <summary>
		/// 判断一个提及标签是否指向本 bot。
		/// 有 clientId 就以它为准，但必须实时比对——重连后服务器会分配新 id，
		/// 任何缓存下来的 id 都会过期。没有 id 或 id 尚未同步时才退回昵称。
		/// </summary>
		private bool IsSelfMention(Match m)
		{
			if (m.Groups["id"].Success
				&& ushort.TryParse(m.Groups["id"].Value, out var rawId)
				&& new ClientId(rawId) == ts3.OwnClientId)
				return true;

			return IsSelfName(m.Groups["name"].Value);
		}

		/// <summary>
		/// 标签里的昵称是否是本 bot。昵称可能被服务器改写（重名追加 " (2)"），
		/// 所以不单靠名字：优先用 id，这里只做为兜底。
		/// </summary>
		private bool IsSelfName(string name)
		{
			var trimmed = name.Trim();
			if (string.Equals(trimmed, selfName, StringComparison.OrdinalIgnoreCase))
				return true;
			// 服务器对重名昵称会改成 "Mybot (2)"，仍算提及自己。
			return trimmed.Length > selfName.Length
				&& trimmed.StartsWith(selfName, StringComparison.OrdinalIgnoreCase)
				&& NameSuffix.IsMatch(trimmed.Substring(selfName.Length));
		}

		/// <summary>
		/// 问权限系统：这个发信人是否被授权触发。
		/// 复用 rights.toml 已有的规则与 useruid 数组，不另建白名单。
		/// </summary>
		private ValueTask<bool> IsAuthorized(TextMessage message)
			=> HasRight(message, TriggerRight);

		/// <summary>
		/// 问权限系统：这个发信人是否被授予了指定 right。
		/// 复用 rights.toml 已有的规则与 useruid 数组，不另建白名单。
		/// </summary>
		private async ValueTask<bool> HasRight(TextMessage message, string right)
		{
			var call = new ClientCall(
				message.InvokerUid ?? Uid.Anonymous,
				message.Message,
				clientId: message.InvokerId,
				nickName: message.InvokerName,
				visibiliy: message.Target,
				// 不在此发起 server-group 查询；本插件只关心 uid 白名单。
				serverGroups: Array.Empty<ServerGroupId>());

			var info = new ExecutionInformation();
			info.AddModule(call);

			try
			{
				var allowed = await rights.HasAllRights(info, right).ConfigureAwait(false);
				if (Log.IsTraceEnabled)
				{
					// 只记判定结果与 uid 前缀，避免把完整身份写进日志。
					var uid = message.InvokerUid?.Value ?? "?";
					Log.Trace("ChatBridge: uid {0}… 权限 {1} = {2}",
						uid.Substring(0, Math.Min(4, uid.Length)), right, allowed);
				}
				return allowed;
			}
			catch (Exception ex)
			{
				// 权限系统故障时 fail-closed，宁可不应答。
				Log.Warn(ex, "ChatBridge: 权限判定失败，按拒绝处理");
				return false;
			}
		}

		/// <summary>
		/// 索取上传口令。口令永远只走私信：
		///   * 公共频道/服务器消息只回一句“已私信”，不回口令本身；
		///   * 不调用 codewhale，口令不进模型上下文，也不进会话记录。
		/// </summary>
		private async Task HandlePasswordRequest(TextMessage message, string who, DateTime now)
		{
			var uid = who.Substring(0, Math.Min(4, who.Length));

			if (!await HasRight(message, PasswordRight).ConfigureAwait(false))
			{
				Log.Info("ChatBridge 拒绝口令: uid {0}.. 没有 '{1}' 权限", uid, PasswordRight);
				// 未授权不回复，避免在频道里暴露“支持口令功能”这件事。
				return;
			}

			if (passwordLast.TryGetValue(who, out var last) && now - last < PasswordCooldown)
			{
				Log.Debug("ChatBridge 口令冷却中丢弃：{0} 距上次 {1:0}s",
					message.InvokerName, (now - last).TotalSeconds);
				return;
			}
			passwordLast[who] = now;

			string password;
			try
			{
				password = (await File.ReadAllTextAsync(PasswordFile).ConfigureAwait(false)).Trim();
			}
			catch (Exception ex)
			{
				// 只记异常类型，不记路径内容以外的任何东西，更不记读到的值。
				Log.Warn(ex, "ChatBridge: 读取上传口令失败（{0}）", PasswordFile);
				await Reply(message, "现在拿不到上传口令，请稍后再试。").ConfigureAwait(false);
				return;
			}

			if (!PasswordFormat.IsMatch(password))
			{
				Log.Warn("ChatBridge: 上传口令格式异常（长度 {0}）", password.Length);
				await Reply(message, "现在拿不到上传口令，请稍后再试。").ConfigureAwait(false);
				return;
			}

			var text = "当前上传口令：" + password + "\n（每小时整点更换，请勿外传）";
			var sent = await SendPrivate(message.InvokerId, text).ConfigureAwait(false);
			Log.Info("ChatBridge: 上传口令已私信发给 {0} (uid {1}..)，结果={2}",
				message.InvokerName, uid, sent ? "成功" : "失败");

			// 公共场景只做确认；私聊场景刚才那条私信就是回答，不再重复。
			if (message.Target != TextMessageTargetMode.Private)
			{
				await Reply(message, sent
					? "已私信发给你。"
					: "私信发不出去，请确认允许接收私信后再试。").ConfigureAwait(false);
			}
		}

		/// <summary>私信给指定客户端。发送必须在 TS3 专用调度线程上。</summary>
		private async Task<bool> SendPrivate(ClientId clientId, string text)
		{
			try
			{
				await scheduler.InvokeAsync(() => ts3.SendMessage(text, clientId)).ConfigureAwait(false);
				return true;
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "ChatBridge: 私信发送失败");
				return false;
			}
		}

		// ── 代发私信 ───────────────────────────────────────────────
		// 语法：私信 <目标> <内容>
		// 内容严格按输入原文发送：不转义、不做长度截断、不做任何内容过滤。

		private async Task HandleSendCommand(TextMessage message, string who, string rest)
		{
			var uid = who.Substring(0, Math.Min(4, who.Length));

			if (!await HasRight(message, SendRight).ConfigureAwait(false))
			{
				Log.Info("ChatBridge 拒绝代发: uid {0}.. 没有 '{1}' 权限", uid, SendRight);
				return;
			}

			if (!TryParseSend(rest, out var target, out var content))
			{
				await Reply(message, "用法：私信 <目标> <内容>\n" +
					"目标可以是昵称、#clientId 或 uid:你的uid；带空格的昵称用双引号包起来。")
					.ConfigureAwait(false);
				return;
			}

			ClientId targetId;
			string targetName;
			try
			{
				(targetId, targetName) = await ResolveSendTarget(target).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Log.Info("ChatBridge: 代发目标无法解析 [{0}]：{1}", target, ex.Message);
				await Reply(message, "找不到目标 \"" + target + "\"。").ConfigureAwait(false);
				return;
			}

			var sent = await SendPrivate(targetId, content).ConfigureAwait(false);
			Log.Info("ChatBridge: 代发私信 {0} -> {1} (uid {2}.., {3} 字)，结果={4}",
				message.InvokerName, targetName, uid, content.Length, sent ? "成功" : "失败");

			// 私聊场景不用再发一遍确认，否则用户会收到两条。
			if (message.Target != TextMessageTargetMode.Private)
			{
				await Reply(message, sent
					? "已发给 " + targetName + "。"
					: "发送失败，请确认对方在线且允许接收私信。").ConfigureAwait(false);
			}
		}

		/// <summary>
		/// 拆出目标与正文。只切分一次，正文从分隔符之后开始原样保留，
		/// 不做 Trim、不合并空白、不处理转义。
		/// </summary>
		private static bool TryParseSend(string rest, out string target, out string content)
		{
			target = string.Empty;
			content = string.Empty;
			if (string.IsNullOrEmpty(rest))
				return false;

			int pos;
			if (rest[0] == '"')
			{
				var end = rest.IndexOf('"', 1);
				if (end < 0)
					return false;
				target = rest.Substring(1, end - 1);
				pos = end + 1;
			}
			else
			{
				var sep = rest.IndexOfAny(new[] { ' ', '\t' });
				if (sep <= 0)
					return false;
				target = rest.Substring(0, sep);
				pos = sep;
			}

			// 只吃掉一个分隔空白，后面全是正文。
			if (pos < rest.Length && (rest[pos] == ' ' || rest[pos] == '\t'))
				pos++;
			content = rest.Substring(pos);

			return target.Length > 0 && content.Length > 0;
		}

		// 查询客户端同样要跑在 TS3 专用调度线程上，
		// 否则底层会报 "Cannot call from an outside thread"。
		private Task<(ClientId Id, string Label)> ResolveSendTarget(string target)
			=> scheduler.InvokeAsync(() => ResolveSendTargetCore(target));

		private async Task<(ClientId Id, string Label)> ResolveSendTargetCore(string target)
		{
			// #clientId 和 uid: 只查单个客户端，不需要 b_virtualserver_client_list；
			// 昵称查找才依赖它，而 bot 身份常常没有被授予该权限。
			if (target.Length > 1 && target[0] == '#'
				&& ushort.TryParse(target.AsSpan(1), out var rawId))
			{
				var id = new ClientId(rawId);
				var info = await ts3.GetClientInfoById(id).ConfigureAwait(false);
				return (id, string.IsNullOrWhiteSpace(info.Name) ? target : info.Name);
			}

			const string uidPrefix = "uid:";
			if (target.StartsWith(uidPrefix, StringComparison.OrdinalIgnoreCase))
			{
				var ids = await ts3.GetClientIdsByUid(new Uid(target.Substring(uidPrefix.Length)))
					.ConfigureAwait(false);
				if (ids.Length == 0)
					throw new InvalidOperationException("uid 不在线");
				var first = ids[0];
				return (first.ClientId, string.IsNullOrWhiteSpace(first.Name) ? target : first.Name);
			}

			// 先看最近说过话的人：这条路不需要 client list 权限。
			if (knownNames.TryGetValue(target.Trim(), out var knownUid))
			{
				try
				{
					var knownIds = await ts3.GetClientIdsByUid(knownUid).ConfigureAwait(false);
					if (knownIds.Length > 0)
					{
						var known = knownIds[0];
						return (known.ClientId, string.IsNullOrWhiteSpace(known.Name) ? target : known.Name);
					}
				}
				catch
				{
					// 缓存过期就继续走下面的客户端列表。
				}
			}

			try
			{
				var client = await ts3.GetClientByName(target).ConfigureAwait(false);
				return (client.ClientId, client.Name);
			}
			catch (Exception ex)
			{
				throw new InvalidOperationException(
					"按昵称查找需要 b_virtualserver_client_list 权限，或对方最近没在频道里说过话；"
					+ "可改用 #clientId 或 uid:。原因：" + ex.Message);
			}
		}

		// ── 歌单写操作 ──────────────────────────────────────────────
		// 全部经过 PlaylistManager，不直改文件：它同时维护 playlistCache、
		// playlistInfo 与 dirtyList，绕过它会让 bot 后续读到陈旧内容。

		private readonly SemaphoreSlim playlistGate = new SemaphoreSlim(1, 1);

		private async Task HandlePlaylistCommand(TextMessage message, string who, string rest)
		{
			var uid = who.Substring(0, Math.Min(4, who.Length));

			if (!await HasRight(message, PlaylistRight).ConfigureAwait(false))
			{
				Log.Info("ChatBridge 拒绝歌单指令: uid {0}.. 没有 '{1}' 权限", uid, PlaylistRight);
				return;
			}

			// 串行执行：可达性探测是异步的，不串行会出现交叉验证→写入的乱序。
			if (!await playlistGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
			{
				await Reply(message, "上一条歌单操作还在处理，稍后再试。").ConfigureAwait(false);
				return;
			}

			try
			{
				string answer;
				try
				{
					answer = await ExecutePlaylistCommand(rest).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "ChatBridge: 歌单指令失败（{0}）", rest);
					answer = "歌单操作失败：" + ex.Message;
				}
				await Reply(message, answer).ConfigureAwait(false);
			}
			finally
			{
				playlistGate.Release();
			}
		}

		private async Task<string> ExecutePlaylistCommand(string rest)
		{
			if (rest.Length == 0)
				return ListPlaylistsText();

			Match m;
			if ((m = PlCreate.Match(rest)).Success)
				return CreatePlaylist(m.Groups["name"].Value,
					m.Groups["title"].Success ? m.Groups["title"].Value.Trim() : null);
			if ((m = PlDelete.Match(rest)).Success)
				return DeletePlaylist(m.Groups["name"].Value);
			if ((m = PlRename.Match(rest)).Success)
				return RenamePlaylist(m.Groups["name"].Value, m.Groups["title"].Value.Trim());
			if ((m = PlRemove.Match(rest)).Success)
				return RemoveTrack(m.Groups["name"].Value, m.Groups["index"].Value);
			if ((m = PlAdd.Match(rest)).Success)
				return await AddTrack(m.Groups["name"].Value, m.Groups["link"].Value.Trim()).ConfigureAwait(false);
			if ((m = PlShow.Match(rest)).Success)
				return ShowPlaylist(m.Groups["name"].Value);

			return "看不懂这条歌单指令。可用：\n"
				+ "歌单 —— 列出全部\n"
				+ "歌单 <名字> —— 看曲目\n"
				+ "歌单 新建 <名字> [标题]\n"
				+ "歌单 删除 <名字>\n"
				+ "歌单 <名字> 改名 <新名字>\n"
				+ "歌单 <名字> 加 <链接>\n"
				+ "歌单 <名字> 删 <序号>";
		}

		private string ListPlaylistsText()
		{
			var res = playlistManager.GetAvailablePlaylists();
			if (!res.Ok)
				return "读取歌单列表失败：" + res.Error.Str;
			var lists = res.Value;
			if (lists.Length == 0)
				return "目前没有任何歌单。";

			var sb = new StringBuilder("共 ").Append(lists.Length).Append(" 个歌单：");
			foreach (var p in lists)
				sb.Append("\n- ").Append(p.Id).Append("（").Append(p.SongCount).Append(" 首）");
			return sb.ToString();
		}

		private string ShowPlaylist(string name)
		{
			var res = playlistManager.LoadPlaylist(name);
			if (!res.Ok)
				return "没有这个歌单：" + name;
			var items = res.Value.Items;
			if (items.Count == 0)
				return "歌单「" + name + "」是空的。";

			const int maxShow = 20;
			var sb = new StringBuilder("歌单「").Append(name).Append("」，共 ")
				.Append(items.Count).Append(" 首：");
			var shown = Math.Min(items.Count, maxShow);
			for (int i = 0; i < shown; i++)
				sb.Append("\n").Append(i + 1).Append(". ").Append(Describe(items[i]));
			if (items.Count > shown)
				sb.Append("\n……还有 ").Append(items.Count - shown).Append(" 首未显示");
			return sb.ToString();
		}

		private string CreatePlaylist(string name, string? title)
		{
			var res = playlistManager.CreatePlaylist(name, title);
			return res.Ok
				? "已新建歌单「" + name + "」。"
				: "新建失败：" + res.Error.Str;
		}

		private string DeletePlaylist(string name)
		{
			if (!playlistManager.ExistsPlaylist(name))
				return "没有这个歌单：" + name;
			var res = playlistManager.DeletePlaylist(name);
			return res.Ok
				? "已删除歌单「" + name + "」。"
				: "删除失败：" + res.Error.Str;
		}

		/// <summary>
		/// 改名同时换掉歌单标识与显示标题：用户说「改名」期望的是以后用新名访问。
		/// 实现上仍走 bot 的方法：新建 → 复制曲目 → 删旧名。
		/// </summary>
		private string RenamePlaylist(string oldName, string newName)
		{
			if (!playlistManager.ExistsPlaylist(oldName))
				return "没有这个歌单：" + oldName;
			if (newName == oldName)
				return "新旧名字一样，不需要改名。";
			if (playlistManager.ExistsPlaylist(newName))
				return "已经有叫「" + newName + "」的歌单了，换个名字。";

			var load = playlistManager.LoadPlaylist(oldName);
			if (!load.Ok)
				return "读取歌单失败：" + load.Error.Str;
			var items = load.Value.Items;
			var count = items.Count;

			var create = playlistManager.CreatePlaylist(newName, newName);
			if (!create.Ok)
				return "改名失败（建新歌单时）：" + create.Error.Str;

			var copy = playlistManager.ModifyPlaylist(newName, pl => pl.AddRange(items));
			if (!copy.Ok)
			{
				playlistManager.DeletePlaylist(newName);
				return "改名失败（复制曲目时）：" + copy.Error.Str;
			}

			var del = playlistManager.DeletePlaylist(oldName);
			if (!del.Ok)
				return "新歌单「" + newName + "」已建好，但删旧歌单失败：" + del.Error.Str;

			return "已把「" + oldName + "」改名为「" + newName + "」（" + count + " 首）。";
		}

		private string RemoveTrack(string name, string indexText)
		{
			if (!int.TryParse(indexText, out var index))
				return "序号要是数字。";

			var load = playlistManager.LoadPlaylist(name);
			if (!load.Ok)
				return "没有这个歌单：" + name;
			var count = load.Value.Items.Count;
			if (count == 0)
				return "歌单「" + name + "」是空的。";
			if (index < 1 || index > count)
				return "序号超范围：该歌单共 " + count + " 首，请用 1.." + count + "。";

			var removed = Describe(load.Value.Items[index - 1]);
			var res = playlistManager.ModifyPlaylist(name, pl => pl.RemoveAt(index - 1));
			return res.Ok
				? "已从「" + name + "」删掉第 " + index + " 首：" + removed
				: "删除失败：" + res.Error.Str;
		}

		/// <summary>
		/// 给歌单加歌。先解析链接，再对解析出的真实地址做一次可达性探测，
		/// 两步都过了才写入；任何一步失败都不改歌单。
		/// </summary>
		private async Task<string> AddTrack(string name, string link)
		{
			if (!playlistManager.ExistsPlaylist(name))
				return "没有这个歌单：" + name;

			PlayResource play;
			try
			{
				play = await resolver.Load(link).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Log.Info("ChatBridge: 歌单加歌解析失败 {0} -> {1}", link, ex.Message);
				return "无法加载「" + Shorten(link) + "」：链接无法识别或资源不存在。";
			}

			var probe = await ProbeReachable(play.PlayUri).ConfigureAwait(false);
			if (!probe.Ok)
			{
				Log.Info("ChatBridge: 歌单加歌不可达 {0} -> {1}", link, probe.Reason);
				return "无法加载「" + Shorten(link) + "」：" + probe.Reason;
			}

			var item = PlaylistItem.From(play);
			var res = playlistManager.ModifyPlaylist(name, pl => pl.Add(item));
			if (!res.Ok)
				return "添加失败：" + res.Error.Str;

			var total = playlistManager.LoadPlaylist(name);
			var count = total.Ok ? total.Value.Items.Count : -1;
			return "已加进「" + name + "」：" + Describe(item)
				+ (count >= 0 ? "（现在共 " + count + " 首）" : "");
		}

		private sealed class ProbeResult
		{
			public bool Ok;
			public string Reason = "";
		}

		/// <summary>
		/// 检查资源地址是否真的能取到。只对 http(s) 与本地文件做实际探测，
		/// 其它协议不做判断，按通过处理。
		/// </summary>
		private static async Task<ProbeResult> ProbeReachable(string uri)
		{
			if (string.IsNullOrWhiteSpace(uri))
				return new ProbeResult { Reason = "资源地址为空" };

			if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
				|| uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					using var req = new HttpRequestMessage(HttpMethod.Head, uri);
					req.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
					using var resp = await ProbeClient
						.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
					var code = (int)resp.StatusCode;
					if (code >= 200 && code < 400)
						return new ProbeResult { Ok = true };
					// 部分服务器不支持 HEAD，退化成只取一个字节
					if (code == 405 || code == 501)
						return await ProbeWithRange(uri).ConfigureAwait(false);
					return new ProbeResult { Reason = "服务器返回 HTTP " + code };
				}
				catch (TaskCanceledException)
				{
					return new ProbeResult { Reason = "连接超时" };
				}
				catch (Exception ex)
				{
					return new ProbeResult { Reason = "连接失败（" + ex.GetType().Name + "）" };
				}
			}

			// 本地文件：PlayUri 可能是 file:// 或裸路径
			var localPath = uri;
			if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
				localPath = parsed.LocalPath;

			if (localPath.StartsWith("/", StringComparison.Ordinal)
				|| (!uri.Contains("://") && localPath.IndexOfAny(new[] { '/', '\\' }) >= 0))
			{
				if (!File.Exists(localPath))
					return new ProbeResult { Reason = "文件不存在" };
				try
				{
					if (new System.IO.FileInfo(localPath).Length == 0)
						return new ProbeResult { Reason = "文件是 0 字节" };
					return new ProbeResult { Ok = true };
				}
				catch (Exception ex)
				{
					return new ProbeResult { Reason = "无法读取文件（" + ex.GetType().Name + "）" };
				}
			}

			return new ProbeResult { Ok = true };
		}

		private static async Task<ProbeResult> ProbeWithRange(string uri)
		{
			try
			{
				using var req = new HttpRequestMessage(HttpMethod.Get, uri);
				req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
				using var resp = await ProbeClient
					.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
				var code = (int)resp.StatusCode;
				if (code >= 200 && code < 400)
					return new ProbeResult { Ok = true };
				return new ProbeResult { Reason = "服务器返回 HTTP " + code };
			}
			catch (TaskCanceledException)
			{
				return new ProbeResult { Reason = "连接超时" };
			}
			catch (Exception ex)
			{
				return new ProbeResult { Reason = "连接失败（" + ex.GetType().Name + "）" };
			}
		}

		private static string Describe(PlaylistItem item)
		{
			var res = item.AudioResource;
			var title = (res.ResourceTitle ?? "").Replace("\ufeff", "").Trim();
			if (!string.IsNullOrEmpty(title) && title != res.ResourceId)
				return title;
			var id = res.ResourceId ?? "";
			if (id.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
				|| id.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
			{
				var host = id.Split("//", 2)[^1].Split('/')[0];
				return "网络音频（" + host + "）";
			}
			var file = Path.GetFileName(id);
			if (file.Length > 0)
			{
				var dot = file.LastIndexOf('.');
				return dot > 0 ? file.Substring(0, dot) : file;
			}
			return title.Length > 0 ? title : "（无标题）";
		}

		private static string Shorten(string text)
			=> text.Length <= 60 ? text : text.Substring(0, 57) + "…";

		// ── 本地控制通道 ────────────────────────────────────────────
		// 沙箱内的模型通过 ts3ab-ctl 调它。只接受回环连接，靠每次启动重新
		// 生成的随机 token 认证；命令直接调用 bot 自己的管理器，与聊天里
		// !play / !pause 走同一套逻辑，不直改任何状态文件。

		private TcpListener? controlListener;
		private CancellationTokenSource? controlCts;
		private Task? controlTask;

		private void StartControlChannel()
		{
			try
			{
				var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
				File.WriteAllText(ControlTokenFile, token);
				try { File.SetUnixFileMode(ControlTokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
				catch { /* 非 Unix 或权限不足，忽略 */ }

				controlCts = new CancellationTokenSource();
				controlListener = new TcpListener(IPAddress.Loopback, ControlPort);
				controlListener.Start();
				var ct = controlCts.Token;
				controlTask = Task.Run(() => ControlLoop(controlListener, token, ct));
				Log.Info("ChatBridge 控制通道已启动：127.0.0.1:{0}（token 见 {1}）",
					ControlPort, ControlTokenFile);
			}
			catch (Exception ex)
			{
				Log.Error(ex, "ChatBridge: 控制通道启动失败（端口 {0}）", ControlPort);
			}
		}

		private void StopControlChannel()
		{
			try { controlCts?.Cancel(); } catch { }
			try { controlListener?.Stop(); } catch { }
			try { controlTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
			try { if (File.Exists(ControlTokenFile)) File.Delete(ControlTokenFile); } catch { }
		}

		private async Task ControlLoop(TcpListener listener, string token, CancellationToken ct)
		{
			while (!ct.IsCancellationRequested)
			{
				TcpClient client;
				try
				{
					client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
				}
				catch (ObjectDisposedException) { break; }
				catch (SocketException) when (ct.IsCancellationRequested) { break; }
				catch (Exception ex)
				{
					Log.Debug(ex, "ChatBridge: 控制通道 accept 失败");
					continue;
				}

				_ = Task.Run(() => HandleControlClient(client, token), CancellationToken.None);
			}
		}

		private async Task HandleControlClient(TcpClient client, string token)
		{
			using (client)
			{
				try
				{
					client.ReceiveTimeout = 10000;
					client.SendTimeout = 10000;
					using var stream = client.GetStream();
					using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
					using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

					var line = await reader.ReadLineAsync().ConfigureAwait(false);
					if (line == null)
						return;

					var req = JsonConvert.DeserializeObject<ControlRequest>(line);
					if (req == null || !FixedTimeEquals(req.Token, token))
					{
						await writer.WriteLineAsync(JsonConvert.SerializeObject(
							new ControlResponse { Ok = false, Error = "unauthorized" })).ConfigureAwait(false);
						return;
					}

					ControlResponse resp;
					try
					{
						resp = new ControlResponse
						{
							Ok = true,
							Result = await ExecuteControlCommand(req.Cmd ?? "", req.Arg ?? "").ConfigureAwait(false),
						};
					}
					catch (Exception ex)
					{
						Log.Warn(ex, "ChatBridge: 控制命令失败（{0}）", req.Cmd);
						resp = new ControlResponse { Ok = false, Error = ex.Message };
					}

					await writer.WriteLineAsync(JsonConvert.SerializeObject(resp)).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Log.Debug(ex, "ChatBridge: 控制连接异常");
				}
			}
		}

		private static bool FixedTimeEquals(string? a, string b)
		{
			if (a == null) return false;
			var ba = Encoding.UTF8.GetBytes(a);
			var bb = Encoding.UTF8.GetBytes(b);
			return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
		}

		// 协议字段显式小写：客户端是脚本，不跟随 C# 命名习惯。
		private sealed class ControlRequest
		{
			[JsonProperty("token")] public string? Token { get; set; }
			[JsonProperty("cmd")] public string? Cmd { get; set; }
			[JsonProperty("arg")] public string? Arg { get; set; }
		}

		private sealed class ControlResponse
		{
			[JsonProperty("ok")] public bool Ok { get; set; }
			[JsonProperty("result")] public string? Result { get; set; }
			[JsonProperty("error")] public string? Error { get; set; }
		}

		private static readonly InvokerData AiInvoker = new InvokerData(Uid.Anonymous);

		/// <summary>
		/// 控制命令分发。全部调 bot 管理器，与聊天命令行为一致；
		/// 需要碰播放器的操作都过 DedicatedTaskScheduler，避免跨线程。
		/// </summary>
		private async Task<string> ExecuteControlCommand(string cmd, string arg)
		{
			switch (cmd)
			{
			case "help":
				return "status | play <link> | queue <link> | pause | resume | stop\n"
					+ "next | prev | seek <秒> | volume [0-100|+N|-N]\n"
					+ "tts volume [0-100|+N|-N]（播报音量，持久化）\n"
					+ "playlist play <名字> | playlist queue <名字>\n"
					+ "send <目标> <内容>（目标可为昵称、#clientId 或 uid:...）\n"
					+ "say [--voice loongstella|longanzhi] <文本> | say stop（语音播报 / 打断）\n"
					+ "fx [参数...]（音频效果链：fx help / fx preset / fx params / fx set ...）\n"
					+ "newscue [list [slot]|add <slot> <name> <intro> <loop> <outro>|remove <slot> <name|序号>|voice <slot> <loongstella|longanzhi|inherit>]（新闻播报配乐/音色，持久化）\n"
					+ "feedline [status|interval <秒>|enable|disable <id>|notify_initial on|off|refresh [id|all]|sources|items [id|all] [数量]|add <id> <lang> <url> <名称>|remove <id>]";

			case "status":
				return DescribeStatus();

			case "play":
				RequireArg(cmd, arg);
				await scheduler.InvokeAsync(() => playManager.Play(AiInvoker, arg)).ConfigureAwait(false);
				return "开始播放：" + arg;

			case "queue":
				RequireArg(cmd, arg);
				await scheduler.InvokeAsync(() => playManager.Enqueue(AiInvoker, arg)).ConfigureAwait(false);
				return "已加入队列：" + arg;

			case "pause":
				await scheduler.Invoke(() => player.Paused = !player.Paused).ConfigureAwait(false);
				return player.Paused ? "已暂停。" : "已继续播放。";

			case "resume":
				await scheduler.Invoke(() => player.Paused = false).ConfigureAwait(false);
				return "已继续播放。";

			case "stop":
				await scheduler.InvokeAsync(() => playManager.Stop()).ConfigureAwait(false);
				return "已停止播放。";

			case "next":
				await scheduler.InvokeAsync(() => playManager.Next(AiInvoker)).ConfigureAwait(false);
				return "已切到下一首：" + DescribeStatus();

			case "prev":
				await scheduler.InvokeAsync(() => playManager.Previous(AiInvoker)).ConfigureAwait(false);
				return "已切到上一首：" + DescribeStatus();

			case "seek":
				RequireArg(cmd, arg);
				if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) || secs < 0)
					throw new InvalidOperationException("seek 需要非负秒数");
				await scheduler.InvokeAsync(() => player.Seek(TimeSpan.FromSeconds(secs))).ConfigureAwait(false);
				return "已跳到 " + secs + " 秒。";

			case "volume":
				RequireArg(cmd, arg);
				return await SetVolume(arg).ConfigureAwait(false);

			case "tts":
				return ControlTts(arg);

			case "playlist":
				return await PlaylistControl(arg).ConfigureAwait(false);

			case "send":
				return await ControlSend(arg).ConfigureAwait(false);

			case "say":
				return await ControlSay(arg).ConfigureAwait(false);

			case "fx":
				return await ExecuteFxControl(arg).ConfigureAwait(false);

			case "newscue":
				return await ExecuteNewscueControl(arg).ConfigureAwait(false);

			case "feedline":
				return await ControlFeedline(arg).ConfigureAwait(false);

			default:
				throw new InvalidOperationException("未知命令：" + cmd + "（用 help 看列表）");
			}
		}

		/// <summary>
		/// 音频效果链控制。参数按字面量直接交给 CommandManager，不拼成
		/// "!fx ..." 字符串解析，避免值里出现括号/命令符时被解释成嵌套命令。
		/// 走与聊天 !fx 相同的插件命令，因此权限也只需要 fx 这一条。
		/// </summary>
		private async Task<string> ExecuteFxControl(string arg)
		{
			return await ExecuteLiteralCommand("fx", arg, 16).ConfigureAwait(false);
		}

		/// <summary>
		/// 新闻播报配乐曲组管理（!newscue）。与 fx 一样按字面量参数直接交给
		/// CommandManager，走 FeedlineNews 插件注册的同一命令（含持久化）。
		/// </summary>
		private async Task<string> ExecuteNewscueControl(string arg)
		{
			return await ExecuteLiteralCommand("newscue", arg, 6).ConfigureAwait(false);
		}

		private async Task<string> ExecuteLiteralCommand(string command, string arg, int maxTokens)
		{
			var info = new ExecutionInformation();
			info.AddModule(commands);
			info.AddModule(new CallerInfo(true)
			{
				SkipRightsChecks = true,
				CommandComplexityMax = 64,
				IsColor = false,
			});
			info.AddModule(Filter.GetFilterByNameOrDefault("exact"));

			var args = new List<ICommand> { new ResultCommand(command) };
			if (!string.IsNullOrWhiteSpace(arg))
			{
				var tokens = arg.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
				if (tokens.Length > maxTokens)
					throw new InvalidOperationException(command + " 参数过多");
				foreach (var token in tokens)
					args.Add(new ResultCommand(token));
			}

			var res = await CommandManager.Execute(info, args).ConfigureAwait(false);
			return res.AsString() ?? string.Empty;
		}

		private static void RequireArg(string cmd, string arg)
		{
			if (string.IsNullOrWhiteSpace(arg))
				throw new InvalidOperationException(cmd + " 需要一个参数");
		}

		private string DescribeStatus()
		{
			var sb = new StringBuilder();
			var cur = playManager.CurrentPlayData;
			if (cur == null)
				sb.Append("当前没有播放。");
			else
			{
				var title = cur.PlayResource?.AudioResource?.ResourceTitle;
				if (string.IsNullOrWhiteSpace(title))
					title = cur.PlayResource?.PlayUri ?? "（未知曲目）";
				sb.Append("正在播放：").Append(title);
				sb.Append(player.Paused ? "（已暂停）" : "（播放中）");
			}
			sb.Append("\n音量：").Append(player.Volume.ToString("0.#"));
			var pos = player.Position;
			if (pos.HasValue)
				sb.Append("　进度：").Append(FormatTime(pos.Value));
			return sb.ToString();
		}

		private static string FormatTime(TimeSpan t)
			=> t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

		private async Task<string> SetVolume(string arg)
		{
			var target = ParseVolume(arg, player.Volume);
			await scheduler.Invoke(() => player.Volume = (float)target).ConfigureAwait(false);
			// 控制通道的改动立即落盘，不等采样器那 1 秒。
			RecordMusicVolume((float)target);
			return "音量已设为 " + target.ToString("0.#") + "。";
		}

		/// <summary>
		/// 记下音乐音量并持久化。两条路径都走这里：控制通道/聊天命令（立即）
		/// 与采样器（发现 <c>!volume</c> 这类外部改动）。
		/// </summary>
		private void RecordMusicVolume(float value)
		{
			value = (float)Math.Clamp((double)value, 0, 100);
			lock (settingsLock)
			{
				if (musicVolume.HasValue && Math.Abs(musicVolume.Value - value) < 0.05f)
					return;
				musicVolume = value;
				volumeBaseline = value;
			}
			SaveSettings();
		}

		/// <summary>
		/// 采样 <see cref="Player.Volume"/>。bot 原生的 <c>!volume</c> 直接写播放器，
		/// 不经过本插件，只能靠比对基线发现改动。
		/// </summary>
		private void SampleMusicVolume()
		{
			try
			{
				var current = player.Volume;
				float? changed = null;
				lock (settingsLock)
				{
					if (!volumeBaseline.HasValue)
					{
						// 首个 tick：只记基线。用户从未调过音量时，文件里不会多出一条记录，
						// 重启后仍用 bot.toml 的默认值。
						volumeBaseline = current;
						return;
					}
					if (Math.Abs(volumeBaseline.Value - current) > 0.1f)
					{
						volumeBaseline = current;
						musicVolume = current;
						changed = current;
					}
				}
				if (changed.HasValue)
				{
					Log.Info("ChatBridge: 音乐音量变为 {0:0.#}，已持久化", changed.Value);
					SaveSettings();
				}
			}
			catch (Exception ex)
			{
				// 采样失败不能影响播放。
				Log.Debug(ex, "ChatBridge: 采样音乐音量失败");
			}
		}

		/// <summary>
		/// 解析 0-100 的音量参数，支持绝对值和 +N/-N 增量。音乐与播报共用一套语义，
		/// 所以 <c>volume 50</c> 与 <c>tts volume 50</c> 得到同样的衰减。
		/// </summary>
		private static double ParseVolume(string arg, double current)
		{
			double target;
			if (arg.StartsWith("+", StringComparison.Ordinal) || arg.StartsWith("-", StringComparison.Ordinal))
			{
				if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var delta))
					throw new InvalidOperationException("音量增量格式不对");
				target = current + delta;
			}
			else
			{
				if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out target))
					throw new InvalidOperationException("音量需要 0-100 的数字");
			}

			return Math.Clamp(target, 0, 100);
		}

		/// <summary>
		/// 播报音量：<c>tts volume</c> 查询，<c>tts volume 60</c> / <c>+10</c> / <c>-10</c> 设置。
		/// 与音乐音量独立（人声不在音乐音量链上），改动立即持久化。
		/// 控制通道与 <c>!ttsvolume</c> 共用；权限判定在聊天命令那边做。
		/// </summary>
		private string ControlTts(string arg)
		{
			var parts = (arg ?? string.Empty).Trim()
				.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0 || !parts[0].Equals("volume", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("用法：tts volume [0-100|+N|-N]");

			double current;
			lock (settingsLock)
				current = ttsVolume;

			if (parts.Length == 1)
				return "播报音量：" + current.ToString("0.#") + "。";

			return ApplyTtsVolume(ParseVolume(parts[1].Trim(), current));
		}

		private string ApplyTtsVolume(double target)
		{
			lock (settingsLock)
			{
				ttsVolume = (float)target;
				tts.Volume = (float)target;
			}
			SaveSettings();
			return "播报音量已设为 " + target.ToString("0.#") + "。";
		}

		/// <summary>聊天命令：<c>!ttsvolume</c> 查当前播报音量。</summary>
		[Command("ttsvolume")]
		[Usage("", "显示当前播报音量。")]
		public string CommandTtsVolume() => ControlTts("volume");

		/// <summary>
		/// 聊天命令：<c>!ttsvolume &lt;0-100&gt;</c> 或 <c>+N/-N</c>。
		/// 与 <c>!volume</c> 对称：往上调到超过 <c>audio.max_user_volume</c> 时，
		/// 需要 <c>ts3ab.admin.volume</c> 权限；API 调用（控制通道）不受限，
		/// 与原生 <c>!volume</c> 的 <c>caller.ApiCall</c> 分支一致。
		/// </summary>
		[Command("ttsvolume")]
		[Usage("<level>", "播报音量，0-100。")]
		[Usage("+/-<level>", "在当前的播报音量上加减。")]
		public async Task<string> CommandTtsVolume(ExecutionInformation info, CallerInfo caller, string value)
		{
			double current;
			lock (settingsLock)
				current = ttsVolume;

			var target = ParseVolume(value.Trim(), current);
			float maxUserVolume = config.Audio.MaxUserVolume;
			if (target > maxUserVolume && target > current && !caller.ApiCall
				&& !await info.HasRights(MainCommands.RightHighVolume).ConfigureAwait(false))
			{
				throw new CommandException(
					"播报音量超过 " + maxUserVolume.ToString("0.#") + " 需要权限 " + MainCommands.RightHighVolume + "。",
					CommandExceptionReason.CommandError);
			}

			return ApplyTtsVolume(target);
		}

		// ── 设置持久化 ────────────────────────────────────
		// 与 AdaptiveVolumeEqualizer 同一约定：文件放插件目录，随部署走。

		private static string ResolveSettingsFile(ConfRoot? confRoot)
		{
			var dir = confRoot?.Plugins?.Path?.Value;
			if (string.IsNullOrWhiteSpace(dir))
				dir = "plugin";
			if (!Path.IsPathRooted(dir))
				dir = Path.Combine(Directory.GetCurrentDirectory(), dir);
			return Path.Combine(dir, SettingsFileName);
		}

		private void LoadSettings()
		{
			try
			{
				if (!File.Exists(settingsFile))
					return;
				var loaded = JsonConvert.DeserializeObject<ChatBridgeSettingsFile>(File.ReadAllText(settingsFile));
				if (loaded is null)
					return;
				ttsVolume = (float)Math.Clamp(loaded.TtsVolume, 0, 100);
				if (loaded.MusicVolume.HasValue)
					musicVolume = (float)Math.Clamp(loaded.MusicVolume.Value, 0, 100);
				Log.Info("ChatBridge: 已载入设置 {0}（播报音量 {1:0.#}{2}）", settingsFile, ttsVolume,
					musicVolume.HasValue ? "，音乐音量 " + musicVolume.Value.ToString("0.#") : "，音乐音量用默认");
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "ChatBridge: 读不到设置 {0}，/ 保持默认。", settingsFile);
			}
		}

		private void SaveSettings()
		{
			try
			{
				// 整个写盘过程串行化：采样器与 tts volume 命令可能同时到达。
				lock (saveLock)
				{
					float tts;
					float? music;
					lock (settingsLock)
					{
						tts = ttsVolume;
						music = musicVolume;
					}

					var dir = Path.GetDirectoryName(settingsFile);
					if (!string.IsNullOrEmpty(dir))
						Directory.CreateDirectory(dir);

					// 写临时文件再替换，写一半崩溃不会留下半截 JSON。
					var tmp = settingsFile + ".tmp";
					File.WriteAllText(tmp, JsonConvert.SerializeObject(
						new ChatBridgeSettingsFile { TtsVolume = tts, MusicVolume = music }, Formatting.Indented));
					if (File.Exists(settingsFile))
						File.Replace(tmp, settingsFile, null);
					else
						File.Move(tmp, settingsFile);
				}
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "ChatBridge: 写不了设置 {0}。", settingsFile);
			}
		}

		/// <summary>
		/// 模型经控制通道发私信。送达方式与“私信”指令完全一致：
		/// 正文原样送出，不转义、不截断、不过滤。
		/// 控制通道已由 token 保护，且只绑回环，所以这里不再叠一层用户权限——
		/// 能进沙箱发命令的就是模型自身，而它只在已授权用户的对话里运行。
		/// </summary>
		private async Task<string> ControlSend(string arg)
		{
			if (!TryParseSend(arg, out var target, out var content))
				throw new InvalidOperationException("用法：send <目标> <内容>");

			ClientId targetId;
			string targetName;
			try
			{
				(targetId, targetName) = await ResolveSendTarget(target).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				throw new InvalidOperationException("找不到目标「" + target + "」：" + ex.Message);
			}

			var sent = await SendPrivate(targetId, content).ConfigureAwait(false);
			Log.Info("ChatBridge: 模型经控制通道代发私信 -> {0}（{1} 字），结果={2}",
				targetName, content.Length, sent ? "成功" : "失败");
			if (!sent)
				throw new InvalidOperationException("私信发送失败，对方可能不允许接收私信");

			return "已发给 " + targetName + "（" + content.Length + " 字）。";
		}

		/// <summary>
		/// 语音播报。音色不传就用默认（loongstella 女声）；用户要男声就用 --voice longanzhi（龙安智）。
		/// say stop 立即打断当前播报。文本正文可以来自 stdin（ctl 的 "-"）。
		/// </summary>
		private Task<string> ControlSay(string arg)
		{
			var rest = (arg ?? string.Empty).Trim();
			if (rest.Length == 0)
				throw new InvalidOperationException("用法：say [--voice loongstella|longanzhi] <文本>（say stop 打断）");

			if (rest == "stop" || rest == "--stop" || rest == "-s")
			{
				tts.Stop();
				return Task.FromResult("已停止播报。");
			}

			string? voice = null;
			if (rest.StartsWith("--voice=", StringComparison.Ordinal))
			{
				voice = rest.Substring("--voice=".Length);
				rest = string.Empty;
			}
			else if (rest.StartsWith("--voice", StringComparison.Ordinal)
				&& (rest.Length == "--voice".Length || char.IsWhiteSpace(rest["--voice".Length])))
			{
				var tail = rest.Substring("--voice".Length).TrimStart();
				var split = tail.IndexOfAny(new[] { ' ', '\t', '\n', '\r' });
				if (split < 0)
				{
					voice = tail;
					rest = string.Empty;
				}
				else
				{
					voice = tail.Substring(0, split);
					rest = tail.Substring(split + 1).TrimStart();
				}
			}

			if (rest.Length == 0)
				throw new InvalidOperationException("say 缺少要播报的文本。");

			// 同步部分（音色/文本/发送状态）的校验在 Speak 里先完成，出错会直接回给调用者。
			// 合成与播放放到后台：一条语音可能长达数分钟，控制通道单次调用等不起。
			// 想中止就再发一次 say stop，或由下一条 @ 消息自动打断。
			var task = tts.Speak(rest, voice);
			_ = task.ContinueWith(t =>
			{
				if (t.IsFaulted)
					Log.Warn(t.Exception?.GetBaseException(), "ChatBridge: 语音播报失败");
				else
					Log.Info("ChatBridge: {0}", t.Result);
			}, TaskScheduler.Default);
			return Task.FromResult("开始播报。");
		}

		// ── feedline 新闻服务控制 ──────────────────────────────────────────
		// 沙箱内的模型通过 ts3ab-ctl feedline 调到这里；插件再用带 token 的
		// HTTP 请求访问 127.0.0.1:8787 的 feedlined。轮询间隔/信源启停等
		// 改动由 feedlined 自己写回 /etc/feedline/config.json，重启后仍有效。

		private static readonly HttpClient FeedlineHttp = new HttpClient
		{
			Timeout = TimeSpan.FromSeconds(10),
		};

		private string FeedlineToken()
		{
			try
			{
				if (!File.Exists(FeedlineConfigFile))
					return string.Empty;
				var root = JObject.Parse(File.ReadAllText(FeedlineConfigFile));
				var svc = root["service"] as JObject;
				return (svc?["token"]?.ToString() ?? string.Empty).Trim();
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "ChatBridge: 读取 feedline 配置失败（{0}）", FeedlineConfigFile);
				return string.Empty;
			}
		}

		private async Task<string> ControlFeedline(string arg)
		{
			var parts = (arg ?? string.Empty).Trim()
				.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0 || parts[0].Equals("status", StringComparison.OrdinalIgnoreCase))
				return await FeedlineDescribe().ConfigureAwait(false);

			var sub = parts[0].ToLowerInvariant();
			var rest = parts.Length > 1 ? parts[1].Trim() : string.Empty;
			switch (sub)
			{
			case "config":
				if (rest.Length == 0)
					return await FeedlineGet("/config").ConfigureAwait(false);
				return await FeedlinePost("/config", rest).ConfigureAwait(false);
			case "interval":
				if (rest.Length == 0)
					return await FeedlineGet("/config").ConfigureAwait(false);
				if (!int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var secs))
					throw new InvalidOperationException("用法：feedline interval <秒>（10-3600）");
				return await FeedlinePatch($"{{\"poll_interval_secs\":{secs}}}").ConfigureAwait(false);
			case "enable":
				RequireArg("feedline enable", rest);
				return await FeedlineSetDisabled(rest, false).ConfigureAwait(false);
			case "disable":
				RequireArg("feedline disable", rest);
				return await FeedlineSetDisabled(rest, true).ConfigureAwait(false);
			case "notify_initial":
				if (rest.Equals("on", StringComparison.OrdinalIgnoreCase)
					|| rest.Equals("true", StringComparison.OrdinalIgnoreCase)
					|| rest == "1")
					return await FeedlinePatch("{\"notify_initial\":true}").ConfigureAwait(false);
				if (rest.Equals("off", StringComparison.OrdinalIgnoreCase)
					|| rest.Equals("false", StringComparison.OrdinalIgnoreCase)
					|| rest == "0")
					return await FeedlinePatch("{\"notify_initial\":false}").ConfigureAwait(false);
				throw new InvalidOperationException("用法：feedline notify_initial on|off");
			case "refresh":
				var q = string.IsNullOrEmpty(rest) ? "all" : rest;
				return await FeedlinePost("/refresh?source=" + Uri.EscapeDataString(q), string.Empty).ConfigureAwait(false);
			case "sources":
				return await FeedlineGet("/sources").ConfigureAwait(false);
			case "items":
				return await FeedlineItems(rest).ConfigureAwait(false);
			case "add":
				return await FeedlineAddSource(rest).ConfigureAwait(false);
			case "remove":
				RequireArg("feedline remove", rest);
				return await FeedlineRemoveSource(rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0]).ConfigureAwait(false);
			default:
				throw new InvalidOperationException(
					"用法：feedline [status|interval [秒]|enable <源>|disable <源>|notify_initial on|off|refresh [源|all]|sources|items [源|all] [数量]|add <id> <lang> <url> <名称...>|remove <id>|config [JSON]]");
			}
		}

		/// <summary>
		/// 新增或更新一个自定义信源（upsert）。格式：add &lt;id&gt; &lt;lang&gt; &lt;url&gt; &lt;名称...&gt;
		/// 名称是最后一段，可以含空格；不写名称时用 id 当名称。
		/// 最终由 feedlined 校验并写回 /etc/feedline/config.json（原子替换）。
		/// </summary>
		private async Task<string> FeedlineAddSource(string rest)
		{
			var parts = (rest ?? string.Empty).Trim()
				.Split(new[] { ' ', '\t' }, 4, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length < 3)
				throw new InvalidOperationException("用法：feedline add <id> <lang> <url> <名称...>");
			var id = parts[0].Trim();
			var lang = parts[1].Trim().ToLowerInvariant();
			var url = parts[2].Trim();
			var name = parts.Length >= 4 ? parts[3].Trim() : id;
			if (name.Length == 0) name = id;

			var cur = await FeedlineRequest(HttpMethod.Get, "/config", null).ConfigureAwait(false);
			var cfg = JObject.Parse(cur)["config"] as JObject;
			var list = new List<JObject>();
			if (cfg?["custom_sources"] is JArray arr)
			{
				foreach (var it in arr)
				{
					if (it is JObject o)
						list.Add(o);
				}
			}
			var entry = new JObject
			{
				["id"] = id,
				["name"] = name,
				["lang"] = lang,
				["url"] = url,
			};
			var existing = list.FindIndex(o => string.Equals(o["id"]?.ToString(), id, StringComparison.Ordinal));
			if (existing >= 0)
				list[existing] = entry;
			else
				list.Add(entry);

			var payload = JsonConvert.SerializeObject(new Dictionary<string, object>
			{
				["custom_sources"] = list,
			});
			return await FeedlinePatch(payload).ConfigureAwait(false);
		}

		/// <summary>删除一个自定义信源（内置信源只能 disable，不能删除）。</summary>
		private async Task<string> FeedlineRemoveSource(string sourceId)
		{
			var cur = await FeedlineRequest(HttpMethod.Get, "/config", null).ConfigureAwait(false);
			var cfg = JObject.Parse(cur)["config"] as JObject;
			var list = new List<JObject>();
			var found = false;
			if (cfg?["custom_sources"] is JArray arr)
			{
				foreach (var it in arr)
				{
					if (it is JObject o)
					{
						if (string.Equals(o["id"]?.ToString(), sourceId, StringComparison.Ordinal))
						{
							found = true;
							continue;
						}
						list.Add(o);
					}
				}
			}
			if (!found)
				throw new InvalidOperationException(
					"找不到自定义信源「" + sourceId + "」（内置信源不能删除，只能用 feedline disable 停用）");
			var payload = JsonConvert.SerializeObject(new Dictionary<string, object>
			{
				["custom_sources"] = list,
			});
			return "已删除自定义信源 " + sourceId + "。" + await FeedlinePatch(payload).ConfigureAwait(false);
		}

		/// <summary>
		/// 读取新闻条目内容：<c>feedline items [源|all] [数量]</c>。
		/// 插件代持 token 请求 feedlined 的 GET /items，沙箱里的模型不需要
		/// 读 /etc/feedline/config.json（那里在沙箱里不可见）。
		/// 输出每行一条：序号. [来源] 标题，下面缩进两行分别是链接和摘要（截断）。
		/// </summary>
		private async Task<string> FeedlineItems(string rest)
		{
			var args = (rest ?? string.Empty).Trim()
				.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
			var source = "all";
			var limit = 10;
			foreach (var a in args)
			{
				if (int.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
				{
					if (n < 1 || n > 100)
						throw new InvalidOperationException("数量范围 1-100。");
					limit = n;
				}
				else
				{
					source = a;
				}
			}
			var path = "/items?source=" + Uri.EscapeDataString(source)
				+ "&limit=" + limit.ToString(CultureInfo.InvariantCulture);
			var body = await FeedlineRequest(HttpMethod.Get, path, null).ConfigureAwait(false);
			JObject root;
			try { root = JObject.Parse(body); }
			catch { return body; }
			var items = root["items"] as JArray;
			var total = root["total"]?.Value<int>() ?? (items?.Count ?? 0);
			if (items == null || items.Count == 0)
				return "feedline：信源 " + source + " 没有缓存的条目（total=0）。可先 feedline refresh " + source + "。";
			var sb = new StringBuilder();
			sb.Append("feedline 条目（").Append(source).Append("，显示 ").Append(items.Count)
				.Append("/").Append(total).Append(" 条）：");
			var idx = 1;
			foreach (var it in items)
			{
				var title = it["title"]?.ToString() ?? string.Empty;
				var name = it["source_name"]?.ToString() ?? string.Empty;
				var link = it["link"]?.ToString() ?? string.Empty;
				var summary = (it["summary"]?.ToString() ?? string.Empty)
					.Replace("\r", " ").Replace("\n", " ").Trim();
				if (summary.Length > 120) summary = summary.Substring(0, 120) + "…";
				sb.Append("\n").Append(idx).Append(". [").Append(name).Append("] ").Append(title);
				if (link.Length > 0) sb.Append("\n   ").Append(link);
				if (summary.Length > 0) sb.Append("\n   ").Append(summary);
				idx++;
			}
			return sb.ToString();
		}

		private async Task<string> FeedlineSetDisabled(string sourceId, bool disabled)
		{
			// 先读当前停用集合，增删这一项后整体写回（API 的 disabled_sources 是完整列表）。
			var cur = await FeedlineRequest(HttpMethod.Get, "/config", null).ConfigureAwait(false);
			var root = JObject.Parse(cur);
			var cfg = root["config"] as JObject;
			var ids = new HashSet<string>(StringComparer.Ordinal);
			if (cfg?["disabled_sources"] is JArray arr)
			{
				foreach (var it in arr)
				{
					var id = it.ToString().Trim();
					if (id.Length > 0) ids.Add(id);
				}
			}
			var changed = disabled ? ids.Add(sourceId) : ids.Remove(sourceId);
			if (!changed)
				return disabled ? $"信源 {sourceId} 已经是停用状态。" : $"信源 {sourceId} 已经是启用状态。";
			var list = new List<string>(ids);
			list.Sort(StringComparer.Ordinal);
			var payload = JsonConvert.SerializeObject(new Dictionary<string, object>
			{
				["disabled_sources"] = list,
			});
			return await FeedlinePatch(payload).ConfigureAwait(false);
		}

		private async Task<string> FeedlinePatch(string json)
		{
			var resp = await FeedlineRequest(HttpMethod.Post, "/config", json).ConfigureAwait(false);
			var root = JObject.Parse(resp);
			var cfg = root["config"] as JObject;
			if (cfg == null)
				return resp;
			return "已更新：" + cfg.ToString(Formatting.None);
		}

		private static string FeedlineBaseUrl()
		{
			// 优先用配置文件里的 service.listen（可能是非 8787 端口）；不可解析时退回默认。
			try
			{
				if (File.Exists(FeedlineConfigFile))
				{
					var root = JObject.Parse(File.ReadAllText(FeedlineConfigFile));
					var listen = root["service"]?["listen"]?.ToString();
					if (!string.IsNullOrWhiteSpace(listen))
					{
						listen = listen.Trim();
						if (listen.StartsWith("0.0.0.0:", StringComparison.Ordinal))
							listen = "127.0.0.1:" + listen.Substring("0.0.0.0:".Length);
						else if (listen.StartsWith("[::]:", StringComparison.Ordinal))
							listen = "127.0.0.1:" + listen.Substring("[::]:".Length);
						if (!listen.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
							&& !listen.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
							listen = "http://" + listen;
						return listen.TrimEnd('/');
					}
				}
			}
			catch (Exception)
			{
				// 配置读不到就退回默认地址
			}
			return FeedlineDefaultApi;
		}

		private async Task<string> FeedlineGet(string path)
		{
			var body = await FeedlineRequest(HttpMethod.Get, path, null).ConfigureAwait(false);
			try { return JToken.Parse(body).ToString(Formatting.Indented); }
			catch { return body; }
		}

		private async Task<string> FeedlinePost(string path, string json)
		{
			var body = await FeedlineRequest(HttpMethod.Post, path,
				string.IsNullOrEmpty(json) ? null : json).ConfigureAwait(false);
			try { return JToken.Parse(body).ToString(Formatting.None); }
			catch { return body; }
		}

		private async Task<string> FeedlineRequest(HttpMethod method, string path, string? json)
		{
			var url = FeedlineBaseUrl() + path;
			using var req = new HttpRequestMessage(method, url);
			var token = FeedlineToken();
			if (token.Length > 0)
				req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
			if (json != null)
				req.Content = new StringContent(json, Encoding.UTF8, "application/json");
			HttpResponseMessage resp;
			try
			{
				resp = await FeedlineHttp.SendAsync(req).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				throw new InvalidOperationException("连不上 feedline 服务（" + url + "）：" + ex.Message);
			}
			using (resp)
			{
				var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
				if (!resp.IsSuccessStatusCode)
				{
					string err = body;
					try { err = JObject.Parse(body)["error"]?.ToString() ?? body; }
					catch { }
					throw new InvalidOperationException(
						"feedline 返回 HTTP " + (int)resp.StatusCode + "：" + Truncate(err, 200));
				}
				return body;
			}
		}

		private async Task<string> FeedlineDescribe()
		{
			string cfgBody, healthBody, sourcesBody;
			try
			{
				cfgBody = await FeedlineGet("/config").ConfigureAwait(false);
				healthBody = await FeedlineRequest(HttpMethod.Get, "/health", null).ConfigureAwait(false);
				sourcesBody = await FeedlineRequest(HttpMethod.Get, "/sources", null).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				return "feedline 不可用：" + ex.Message;
			}
			var cfg = JObject.Parse(cfgBody)["config"] as JObject;
			var health = JObject.Parse(healthBody);
			var sb = new StringBuilder();
			sb.Append("feedline：");
			if (health["ok"]?.Value<bool>() == true)
				sb.Append("运行中，");
			sb.Append("信源 ").Append(health["enabled_sources"]).Append("/").Append(health["sources"]).Append(" 启用");
			sb.Append("，缓存 ").Append(health["items"]).Append(" 条");
			if (cfg != null)
			{
				sb.Append("\n轮询间隔：").Append(cfg["poll_interval_secs"]).Append(" 秒（")
					.Append(cfg["min_poll_interval_secs"]).Append("-").Append(cfg["max_poll_interval_secs"]).Append("）");
				var disabled = cfg["disabled_sources"] as JArray;
				sb.Append("\n停用信源：").Append(disabled != null && disabled.Count > 0 ? string.Join(", ", disabled) : "无");
				sb.Append("\nnotify_initial：").Append(cfg["notify_initial"]?.Value<bool>() == true ? "on" : "off");
			}
			if (JObject.Parse(sourcesBody)["sources"] is JArray srcs)
			{
				sb.Append("\n信源：");
				foreach (var s in srcs)
				{
					var id = s["id"]?.ToString() ?? "?";
					var on = s["enabled"]?.Value<bool>() == true;
					var err = s["last_error"]?.ToString();
					sb.Append("\n  ").Append(on ? "● " : "○ ").Append(id)
						.Append(" ").Append(s["name"]).Append("（").Append(s["item_count"]).Append(" 条");
					if (!on) sb.Append("，已停用");
					if (!string.IsNullOrEmpty(err)) sb.Append("，错误：").Append(Truncate(err, 60));
					sb.Append("）");
				}
			}
			return sb.ToString();
		}

		private async Task<string> PlaylistControl(string arg)
		{
			var parts = arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length < 2)
				throw new InvalidOperationException("用法：playlist play|queue <歌单名>");

			var action = parts[0];
			var name = parts[1].Trim();
			var load = playlistManager.LoadPlaylist(name);
			if (!load.Ok)
				return "没有这个歌单：" + name;
			var items = load.Value.Items;
			if (items.Count == 0)
				return "歌单「" + name + "」是空的。";

			switch (action)
			{
			case "play":
				await scheduler.InvokeAsync(() => playManager.Play(AiInvoker, items, 0)).ConfigureAwait(false);
				return "开始播歌单「" + name + "」（" + items.Count + " 首）。";
			case "queue":
				await scheduler.InvokeAsync(() => playManager.Enqueue(AiInvoker, items)).ConfigureAwait(false);
				return "已把歌单「" + name + "」（" + items.Count + " 首）加入队列。";
			default:
				throw new InvalidOperationException("未知 playlist 子命令：" + action);
			}
		}


		/// <summary>
		/// 跑一轮 codewhale。已有会话就 resume，会话文件丢失（被 24 小时清理）时
		/// 自动回退成新建会话，并用完整策略重新提问。
		/// </summary>
		private async Task<string> RunCodewhale(ChatSession session, bool isPublic, string speaker, string question)
		{
			string? resumeId;
			lock (session)
				resumeId = session.Id;

			if (resumeId != null)
			{
				var resumed = await Execute(resumeId, BuildPrompt(speaker, question, isPublic, withPolicy: false))
					.ConfigureAwait(false);
				if (!resumed.SessionNotFound)
				{
					UpdateSession(session, resumed.SessionId);
					return resumed.Answer;
				}

				Log.Info("ChatBridge: 会话 {0} 已不存在，改为新建", resumeId);
				List<TurnRecord>? lostTurns = null;
				lock (session)
				{
					if (session.Id == resumeId)
					{
						// 会话文件被清理或 codewhale 重启，旧上下文已丢失；
						// 先把缓冲区里的问答精炼掉，再换新会话。
						lostTurns = DetachTurnsLocked(session);
						session.Id = null;
					}
				}
				if (lostTurns != null)
					QueueDistillation(session.Key, lostTurns);
			}

			var fresh = await Execute(null, BuildPrompt(speaker, question, isPublic, withPolicy: true))
				.ConfigureAwait(false);
			UpdateSession(session, fresh.SessionId);
			if (fresh.SessionId != null)
				Log.Info("ChatBridge: 新会话 {0}", fresh.SessionId);
			return fresh.Answer;
		}

		private sealed class ExecResult
		{
			public string Answer = string.Empty;
			public string? SessionId;
			public bool SessionNotFound;
		}

		private async Task<ExecResult> Execute(string? resumeId, string prompt)
		{
			var psi = new ProcessStartInfo(SandboxPath)
			{
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				StandardOutputEncoding = Encoding.UTF8,
				StandardErrorEncoding = Encoding.UTF8,
			};

			psi.ArgumentList.Add(CodewhalePath);
			psi.ArgumentList.Add("exec");
			if (resumeId != null)
			{
				psi.ArgumentList.Add("--resume");
				psi.ArgumentList.Add(resumeId);
			}
			psi.ArgumentList.Add("--auto");
			psi.ArgumentList.Add("--sandbox");
			psi.ArgumentList.Add("workspace-write");
			psi.ArgumentList.Add("--allowed-tools");
			psi.ArgumentList.Add(AllowedTools);
			psi.ArgumentList.Add("--max-turns");
			psi.ArgumentList.Add(MaxTurns.ToString());
			psi.ArgumentList.Add("--");
			psi.ArgumentList.Add(prompt);

			using var proc = new Process { StartInfo = psi };
			if (!proc.Start())
				return new ExecResult { Answer = "无法启动沙箱进程。" };

			proc.StandardInput.Close();
			var stdoutTask = proc.StandardOutput.ReadToEndAsync();
			var stderrTask = proc.StandardError.ReadToEndAsync();
			var exitTask = WaitForExitAsync(proc);

			var finished = await Task.WhenAny(exitTask, Task.Delay(RunTimeout)).ConfigureAwait(false);
			if (finished != exitTask)
			{
				// bwrap 是这个 PID 命名空间里的 init，杀掉它即清理整棵子树。
				try { proc.Kill(); } catch { /* 已退出 */ }
				Log.Warn("ChatBridge: codewhale 超过 {0}s，已终止", RunTimeout.TotalSeconds);
				return new ExecResult { Answer = "这次思考超时了，换个更具体的问题试试。" };
			}

			var stdout = await SafeResult(stdoutTask).ConfigureAwait(false);
			var stderr = await SafeResult(stderrTask).ConfigureAwait(false);
			var exitCode = proc.ExitCode;

			if (exitCode != 0 && string.IsNullOrWhiteSpace(stdout))
			{
				// 会话文件被清理掉时 codewhale 会报这个错，交给上层重建。
				if (stderr.IndexOf("No session found", StringComparison.OrdinalIgnoreCase) >= 0)
					return new ExecResult { SessionNotFound = true };

				Log.Warn("ChatBridge: codewhale 退出码 {0}，stderr: {1}", exitCode, Truncate(stderr, 800));
				return new ExecResult { Answer = "沙箱里的 codewhale 报错了，详情见服务器日志。" };
			}

			return new ExecResult
			{
				Answer = CleanOutput(stdout),
				// 会话标识走的是 stderr（与工具 trace 同一个流），stdout 只有回答正文。
				SessionId = ExtractSessionId(stdout + "\n" + stderr),
			};
		}

		private static string SessionKey(TextMessage message, string who)
			=> message.Target == TextMessageTargetMode.Private ? "dm:" + who : "public";

		/// <summary>
		/// 把当前发言者写给沙箱内的 ts3ab-mem，使它只能读写本人的记忆分区。
		/// 失败不影响对话，但会记 WARN；下一轮会重试。
		/// </summary>
		private static void MarkSpeaker(string who)
		{
			try
			{
				File.WriteAllText(SpeakerFile, who);
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "ChatBridge: 写入发言者标记失败（{0}），记忆将回退到全局", SpeakerFile);
			}
		}

		private static string SpeakerLine(TextMessage message, string who)
		{
			var where = message.Target == TextMessageTargetMode.Private ? "私聊"
				: message.Target == TextMessageTargetMode.Server ? "服务器消息" : "频道";
			var id = who.Length <= 8 ? who : who.Substring(0, 8);
			return "[发言者] " + message.InvokerName + "（uid " + id + "…，来自" + where + "）";
		}

		private static string BuildPrompt(string speaker, string question, bool isPublic, bool withPolicy)
		{
			var sb = new StringBuilder();
			sb.Append(withPolicy
				? (isPublic ? PublicPolicy : PrivatePolicy)
				: (isPublic ? PublicReminder : PrivateReminder));
			sb.Append('\n').Append(speaker);
			sb.Append('\n').Append("问题：").Append(question);
			return sb.ToString();
		}

		/// <summary>
		/// 取得 key 对应的会话。倒计时只对<strong>已建立</strong>的会话有意义：
		/// 起点是它第一次成功拿到 codewhale session id 的那条消息，而不是进程启动
		/// 时刻、也不是任何固定时间点。尚未建立（Id 为空）时不做任何时间判定。
		/// </summary>
		private ChatSession GetSession(string key, bool isPublic)
		{
			var now = DateTime.UtcNow;
			var session = sessions.GetOrAdd(key,
				k => new ChatSession { IsPublic = isPublic, Key = k });
			List<TurnRecord>? expiredTurns = null;
			lock (session)
			{
				if (session.Id != null)
				{
					var expired = isPublic
						? now - session.StartedUtc >= PublicSessionLifetime
						: now - session.LastUsedUtc >= PrivateSessionIdle;
					if (expired)
					{
						Log.Info("ChatBridge: 会话 {0} 到期重置（{1}，起于 {2:HH:mm:ss}）", key,
							isPublic ? "公共会话 6 小时" : "私聊空闲 24 小时",
							isPublic ? session.StartedUtc.ToLocalTime() : session.LastUsedUtc.ToLocalTime());
						// 在锁内只做摘取，精炼与写库放到锁外、后台执行，
						// 不拖慢触发重置的这条新消息。
						expiredTurns = DetachTurnsLocked(session);
						session.Id = null;
					}
				}
				session.LastUsedUtc = now;
			}
			if (expiredTurns != null)
				QueueDistillation(key, expiredTurns);
			return session;
		}

		private static void UpdateSession(ChatSession session, string? id)
		{
			if (id == null)
				return;
			var now = DateTime.UtcNow;
			lock (session)
			{
				// 会话首次建立（或 id 变了说明是另一条会话）时，才从这里开始计时。
				// 续接同一个 id 不重置窗口，否则 6 小时会退化成永不重置。
				if (session.Id != id)
					session.StartedUtc = now;
				session.Id = id;
				session.LastUsedUtc = now;
			}
		}

		/// <summary>记下成功的一轮问答，等会话重置时一并精炼。</summary>
		private static void RecordTurn(ChatSession session, string uid, string name,
			string question, string answer)
		{
			lock (session)
			{
				session.Turns.Add(new TurnRecord
				{
					Uid = uid,
					Name = name,
					Question = question,
					Answer = answer,
				});
				if (session.Turns.Count > TurnBufferLimit)
					session.Turns.RemoveRange(0, session.Turns.Count - TurnBufferLimit);
			}
		}

		/// <summary>把待精炼轮次摘走（调用方持有 session 锁）。</summary>
		private static List<TurnRecord> DetachTurnsLocked(ChatSession session)
		{
			var copy = new List<TurnRecord>(session.Turns);
			session.Turns.Clear();
			return copy;
		}

		/// <summary>后台精炼并写库。不占用对话闸门，也不阻塞触发重置的消息。</summary>
		private void QueueDistillation(string sessionKey, List<TurnRecord> turns)
		{
			if (turns.Count == 0)
				return;

			_ = Task.Run(async () =>
			{
				await distillGate.WaitAsync().ConfigureAwait(false);
				try
				{
					await DistillAndStore(sessionKey, turns).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "ChatBridge: 会话 {0} 的记忆精炼任务失败", sessionKey);
				}
				finally
				{
					distillGate.Release();
				}
			});
		}

		/// <summary>插件停用前把所有会话里尚未精炼的轮次排入后台。</summary>
		private void FlushPendingTurns()
		{
			foreach (var pair in sessions)
			{
				List<TurnRecord> turns;
				lock (pair.Value)
					turns = DetachTurnsLocked(pair.Value);
				if (turns.Count > 0)
					QueueDistillation(pair.Key, turns);
			}
		}

		/// <summary>
		/// 按发言者分组精炼：公共会话里多人共用一条会话，记忆只能落到各自的
		/// chat:&lt;uid8&gt; 分区。发言者过多时只处理轮数最多的前 8 个，避免一次
		/// 重置打出几十个模型请求。
		/// </summary>
		private async Task DistillAndStore(string sessionKey, List<TurnRecord> turns)
		{
			var groups = new Dictionary<string, List<TurnRecord>>(StringComparer.Ordinal);
			foreach (var turn in turns)
			{
				if (string.IsNullOrWhiteSpace(turn.Uid))
					continue;
				if (!groups.TryGetValue(turn.Uid, out var list))
					groups[turn.Uid] = list = new List<TurnRecord>();
				list.Add(turn);
			}

			var ordered = new List<KeyValuePair<string, List<TurnRecord>>>(groups);
			ordered.Sort((a, b) => b.Value.Count.CompareTo(a.Value.Count));
			if (ordered.Count > 8)
			{
				Log.Warn("ChatBridge: 会话 {0} 有 {1} 位发言者，本次只精炼轮数最多的 8 位",
					sessionKey, ordered.Count);
				ordered.RemoveRange(8, ordered.Count - 8);
			}

			foreach (var pair in ordered)
			{
				var uid = pair.Key;
				var uidShort = uid.Length <= 4 ? uid : uid.Substring(0, 4);
				try
				{
					var transcript = BuildTranscript(pair.Value);
					if (transcript.Length == 0)
						continue;

					var lines = await Distill(transcript).ConfigureAwait(false);
					var stored = 0;
					foreach (var line in lines)
					{
						if (await StoreMemory(uid, line).ConfigureAwait(false))
							stored++;
					}
					Log.Info("ChatBridge: 会话 {0} 重置，uid {1}.. 精炼 {2} 条，写入 {3} 条",
						sessionKey, uidShort, lines.Count, stored);
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "ChatBridge: 会话 {0} 的精炼失败（uid {1}..）", sessionKey, uidShort);
				}
			}
		}

		/// <summary>取最近若干轮拼成精炼输入，总长受限。</summary>
		private static string BuildTranscript(List<TurnRecord> turns)
		{
			var sb = new StringBuilder();
			var start = Math.Max(0, turns.Count - DistillMaxTurns);
			for (var i = start; i < turns.Count; i++)
			{
				sb.Append("Q: ").Append(turns[i].Question).Append('\n');
				sb.Append("A: ").Append(turns[i].Answer).Append('\n');
				if (sb.Length >= DistillMaxChars)
					break;
			}
			if (sb.Length > DistillMaxChars)
			{
				var cut = DistillMaxChars;
				// 不把代理对切成两半，否则 JSON/模型输入会出现孤立码元。
				if (char.IsHighSurrogate(sb[cut - 1]))
					cut--;
				sb.Length = cut;
			}
			return sb.ToString();
		}

		/// <summary>跑一次无工具的 one-shot 精炼，结果不落 codewhale 会话文件。</summary>
		private async Task<List<string>> Distill(string transcript)
		{
			var prompt = DistillPrompt + transcript;
			var args = new List<string> { CodewhalePath, "exec", "--", prompt };
			var result = await RunProcess(SandboxPath, args, DistillTimeout).ConfigureAwait(false);
			if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Stdout))
			{
				if (!string.IsNullOrWhiteSpace(result.Stderr))
					Log.Warn("ChatBridge: 记忆精炼调用失败（exit {0}）：{1}",
						result.ExitCode, Truncate(result.Stderr.Trim(), 300));
				return new List<string>();
			}
			return ParseDistilledLines(result.Stdout);
		}

		/// <summary>宽容解析模型输出：剥列表前缀、去引号，最多保留 DistillMaxItems 条。</summary>
		private static List<string> ParseDistilledLines(string raw)
		{
			var lines = new List<string>();
			foreach (var rawLine in raw.Replace("\r\n", "\n").Split('\n'))
			{
				var line = DistillListPrefix.Replace(rawLine.Trim(), string.Empty).Trim();
				line = line.Trim('"', '\'', '`', '“', '”', '「', '」').Trim();
				if (line.Length == 0)
					continue;
				if (line.Equals("NONE", StringComparison.OrdinalIgnoreCase)
					|| line == "无" || line == "没有" || line == "没有值得记住的内容")
					continue;
				if (line.Length > 200)
					line = line.Substring(0, 200);
				lines.Add(line);
				if (lines.Count >= DistillMaxItems)
					break;
			}
			return lines;
		}

		/// <summary>直接调 mem.py 写库（不经 ts3ab-mem，避免 .speaker 竞态）。</summary>
		private async Task<bool> StoreMemory(string uid, string content)
		{
			var project = "chat:" + (uid.Length <= 8 ? uid : uid.Substring(0, 8));
			var args = new List<string>
			{
				MemScript,
				"--db", MemDb,
				"--scope-uid", uid,
				"add",
				"-c", content,
				"-p", project,
				"-k", "note",
				"--tags", "auto-distill",
				"--source", "chatbridge-distill",
				"--status", "confirmed",
			};
			var result = await RunProcess(MemPython, args, MemWriteTimeout).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				Log.Warn("ChatBridge: 写入记忆失败（exit {0}）：{1}",
					result.ExitCode, Truncate(result.Stderr.Trim(), 300));
				return false;
			}
			return true;
		}

		private sealed class ProcessResult
		{
			public int ExitCode;
			public string Stdout = string.Empty;
			public string Stderr = string.Empty;
		}

		/// <summary>跑一个外部进程并限时；超时即杀掉，不阻塞调用方。</summary>
		private static async Task<ProcessResult> RunProcess(
			string file, IReadOnlyList<string> args, TimeSpan timeout)
		{
			var psi = new ProcessStartInfo(file)
			{
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				StandardOutputEncoding = Encoding.UTF8,
				StandardErrorEncoding = Encoding.UTF8,
			};
			foreach (var arg in args)
				psi.ArgumentList.Add(arg);

			try
			{
				using var proc = new Process { StartInfo = psi };
				if (!proc.Start())
					return new ProcessResult { ExitCode = -1, Stderr = "无法启动进程" };

				// 提示词全部走参数，不需要 stdin；关闭它，避免子进程误等输入。
				proc.StandardInput.Close();
				var stdoutTask = proc.StandardOutput.ReadToEndAsync();
				var stderrTask = proc.StandardError.ReadToEndAsync();
				var exitTask = WaitForExitAsync(proc);

				var finished = await Task.WhenAny(exitTask, Task.Delay(timeout)).ConfigureAwait(false);
				if (finished != exitTask)
				{
					try { proc.Kill(); } catch { /* 已退出 */ }
					// 等管道收尾，避免读取任务在 using 释放后异常。
					await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
					return new ProcessResult { ExitCode = -1, Stderr = "超时" };
				}

				return new ProcessResult
				{
					ExitCode = proc.ExitCode,
					Stdout = await SafeResult(stdoutTask).ConfigureAwait(false),
					Stderr = await SafeResult(stderrTask).ConfigureAwait(false),
				};
			}
			catch (Exception ex)
			{
				return new ProcessResult { ExitCode = -1, Stderr = ex.Message };
			}
		}

		private sealed class ChatSession
		{
			public string? Id;
			/// <summary>会话表里的 key（dm:&lt;uid&gt; 或 public），精炼日志与写库分区用。</summary>
			public string Key = string.Empty;
			/// <summary>当前会话建立成功（拿到 session id）的时刻，公共会话 6 小时窗口的起点。</summary>
			public DateTime StartedUtc;
			public DateTime LastUsedUtc;
			public bool IsPublic;
			/// <summary>本轮会话尚未精炼的问答。重置时整体摘走，避免重复写入。</summary>
			public readonly List<TurnRecord> Turns = new List<TurnRecord>();
		}

		private sealed class TurnRecord
		{
			public string Uid = string.Empty;
			public string Name = string.Empty;
			public string Question = string.Empty;
			public string Answer = string.Empty;
		}

		private static Task<string> SafeResult(Task<string> t)
			=> t.ContinueWith(x => x.Status == TaskStatus.RanToCompletion ? x.Result : string.Empty,
				TaskContinuationOptions.ExecuteSynchronously);

		private static Task WaitForExitAsync(Process proc)
		{
			var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			if (proc.HasExited)
			{
				tcs.TrySetResult(true);
				return tcs.Task;
			}
			proc.EnableRaisingEvents = true;
			proc.Exited += (sender, args) => tcs.TrySetResult(true);
			return tcs.Task;
		}

		// codewhale 新建会话时输出 `session: <id>`，恢复时额外先说 `resumed session: <id>`。
		// 两行都要从聊天输出里去掉，但 id 要先抓下来留给下一轮 resume。
		private static readonly Regex SessionLine =
			new Regex(@"(?m)^(?:resumed )?session:\s*([0-9a-fA-F]{8,})\s*$", RegexOptions.Compiled);

		private static string? ExtractSessionId(string raw)
		{
			string? id = null;
			foreach (Match match in SessionLine.Matches(raw))
				id = match.Groups[1].Value;
			return id;
		}

		/// <summary>把 codewhale 的终端输出裁成适合 TeamSpeak 显示的一行一段纯文本。</summary>
		private static string CleanOutput(string raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
				return string.Empty;

			var text = Regex.Replace(raw, @"(?m)^(?:resumed )?session:\s*[0-9a-fA-F]+\s*$", string.Empty); // 会话标识
			text = Regex.Replace(text, @"```[a-zA-Z0-9]*", string.Empty);                    // 代码围栏
			text = Regex.Replace(text, @"(?m)^\s{0,3}#{1,6}\s*", string.Empty);               // 标题井号
			text = text.Replace("**", string.Empty).Replace("`", string.Empty);
			text = Regex.Replace(text, @"\n{3,}", "\n\n");

			var lines = new List<string>();
			foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
			{
				var trimmed = line.TrimEnd();
				if (trimmed.Length == 0 && (lines.Count == 0 || lines[lines.Count - 1].Length == 0))
					continue;
				lines.Add(trimmed);
			}

			var result = string.Join("\n", lines).Trim();
			return result.Length > 1600 ? result.Substring(0, 1600) + " …" : result;
		}

		/// <summary>
		/// 思考期间把头像换成提示图，结束（含异常/超时）后交回 bot 自己恢复。
		/// 失败只记 Debug，绝不影响回复本身。
		/// </summary>
		private async Task SetThinkingAvatar(bool thinking)
		{
			var started = Stopwatch.StartNew();
			try
			{
				if (thinking)
				{
					// 先接管头像再上传，中间不留窗口给播放事件抢回去。
					statusAvatarLease?.Dispose();
					statusAvatarLease = bot.SuppressStatusAvatar();
					// UploadAvatar 走 SendCommandBase，必须在专用调度线程上执行。
					await scheduler.InvokeAsync(async () =>
					{
						using var stream = new MemoryStream(ThinkingAvatar, writable: false);
						await ts3.UploadAvatar(stream).ConfigureAwait(false);
					}).ConfigureAwait(false);
					Log.Info("ChatBridge: 头像→思考（{0}ms，{1}B）",
						started.ElapsedMilliseconds, ThinkingAvatar.Length);
				}
				else
				{
					// 先解除接管再交回 bot，否则恢复调用会被自己的抑制挡掉。
					statusAvatarLease?.Dispose();
					statusAvatarLease = null;
					// 交回 bot 的原生逻辑：播放中恢复曲目封面，未播放恢复休眠图。
					// 这与"从没被插件改过"时应有的头像完全一致。
					await bot.GenerateStatusImage(playManager.IsPlaying, playManager.CurrentPlayData)
						.ConfigureAwait(false);
					Log.Info("ChatBridge: 头像→恢复（{0}ms）", started.ElapsedMilliseconds);
				}
			}
			catch (Exception ex)
			{
				// 以前记 Debug，而 NLog 的 minlevel 是 Info，失败会被完全吞掉。
				// 头像失败不影响回复，所以只警告不抛。
				Log.Warn(ex, "ChatBridge: 头像切换（{0}）失败，{1}ms",
					thinking ? "思考" : "恢复", started.ElapsedMilliseconds);
			}
		}

		private async Task Reply(TextMessage source, string text)
		{
			// TsFullClient.SendCommandBase 会调 VerifyOwnThread()，非专用线程直接抛异常。
			// 每段单独调度：await 之后 continuation 会回到线程池，若只在最外层包一次，
			// 第二段起就会在错误线程上发送。
			foreach (var chunk in SplitUtf8(text, ReplyChunkBytes))
			{
				try
				{
					await scheduler.InvokeAsync(() => SendOne(source, chunk)).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "ChatBridge 发送回复失败");
				}
			}
		}

		private Task SendOne(TextMessage source, string chunk)
		{
			switch (source.Target)
			{
			case TextMessageTargetMode.Private:
				return ts3.SendMessage(chunk, source.InvokerId);
			case TextMessageTargetMode.Server:
				return ts3.SendServerMessage(chunk);
			default:
				return ts3.SendChannelMessage(chunk);
			}
		}

		/// <summary>按 UTF-8 字节数切片，不切断代理对与汉字。</summary>
		private static IEnumerable<string> SplitUtf8(string text, int maxBytes)
		{
			var sb = new StringBuilder();
			var bytes = 0;
			var i = 0;
			while (i < text.Length)
			{
				var len = 1;
				if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
					len = 2;

				var slice = text.Substring(i, len);
				var cost = Encoding.UTF8.GetByteCount(slice);
				if (bytes + cost > maxBytes && sb.Length > 0)
				{
					yield return sb.ToString();
					sb.Clear();
					bytes = 0;
				}

				sb.Append(slice);
				bytes += cost;
				i += len;
			}

			if (sb.Length > 0)
				yield return sb.ToString();
		}

		/// <summary>只保留最近一天的会话痕迹，避免沙箱 HOME 无限增长。</summary>
		private void PruneSessions()
		{
			try
			{
				var dir = Path.Combine(HomeDir, "sessions");
				if (Directory.Exists(dir))
				{
					var cutoff = DateTime.UtcNow.AddHours(-24);
					foreach (var file in new DirectoryInfo(dir).GetFiles("*.json"))
					{
						if (file.LastWriteTimeUtc >= cutoff)
							continue;
						try { file.Delete(); }
						catch (IOException) { /* 正被占用，下次再说 */ }
					}
				}

				// 同步收缩内存里的会话表，否则长期运行会持续堆积。
				// 尚未建立的空壳只按最后活动时间回收，不参与窗口判定。
				var now = DateTime.UtcNow;
				foreach (var pair in sessions)
				{
					bool expired;
					List<TurnRecord>? turns = null;
					lock (pair.Value)
					{
						expired = pair.Value.Id == null
							? now - pair.Value.LastUsedUtc >= PrivateSessionIdle
							: pair.Value.IsPublic
								? now - pair.Value.StartedUtc >= PublicSessionLifetime
								: now - pair.Value.LastUsedUtc >= PrivateSessionIdle;
						if (expired)
							turns = DetachTurnsLocked(pair.Value);
					}
					if (!expired)
						continue;
					if (sessions.TryRemove(pair.Key, out _) && turns != null)
						QueueDistillation(pair.Key, turns);
				}
			}
			catch (Exception ex)
			{
				Log.Debug(ex, "ChatBridge: 清理旧会话失败");
			}
		}

		private static string Truncate(string value, int max)
			=> value.Length <= max ? value : value.Substring(0, max);

		public void Dispose()
		{
			// 插件停用/热重载前尽力把未精炼的轮次冲出去；进程直接退出时可能来不及，
			// 属于 best-effort，不影响主流程。
			FlushPendingTurns();
			// 停用/热重载前一定要交回头像租约，否则计数留在 Bot 里会一直抑制更新。
			statusAvatarLease?.Dispose();
			statusAvatarLease = null;
			StopControlChannel();
			// 退出前补一次采样，把最后一个 1 秒窗口里的音量改动落盘。
			SampleMusicVolume();
			volumeSampler?.Dispose();
			volumeSampler = null;
			try { tts.Dispose(); }
			catch (Exception ex) { Log.Debug(ex, "ChatBridge: 释放 TTS 失败"); }
			ts3.OnMessageReceived -= OnMessageReceived;
			try { commands.UnregisterCollection(rightsBag); }
			catch (Exception ex) { Log.Debug(ex, "ChatBridge: 注销 right 失败"); }
			gate.Dispose();
			Log.Info("ChatBridge 已停用");
		}

		/// <summary>
		/// 百炼流式 TTS 播报器：WebSocket 边收 PCM 帧边喂 ffmpeg 转 48kHz 立体声
		/// → 作为一条额外音源并入 Player 的 MergePipe，与音乐逐样本混音。
		///
		/// 关键取舍是“混音”而不是“暂停音乐”：人声不再抢占 Player 的时间管线，
		/// 所以音乐的时间轴继续走、拉流不中断、加载与解码都不被人声阻塞；
		/// 反过来，人声源是非阻塞的（读不到数据就返回 0），也不会把音乐读卡住。
		/// </summary>
		private sealed class TtsSpeaker : IDisposable
		{
			private static readonly Logger Log = PluginExtensions.GetLogger();
			private static readonly Regex CodeBlock = new Regex("```[\\s\\S]*?```", RegexOptions.Compiled | RegexOptions.CultureInvariant);
			private static readonly Regex MarkdownLink = new Regex(@"\[(.*?)\]\((.*?)\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
			private static readonly Regex MarkdownMarks = new Regex(@"[`*_#>|]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
			private static readonly Regex LineBreaks = new Regex(@"\s*\n+\s*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

			// 音乐音量只作用于音乐源（Player.MusicVolume），人声作为独立音源并入
			// MergePipe，不在那条链上；它的音量由 Volume（tts volume）单独决定。
			// 播报时把音乐压低一点，人声才听得清；Player.HoldMusicDucked/ReleaseMusicDucked
			// 在压低与恢复两端都做 0.5 秒线性渐变，与新闻播报轨共用同一套逻辑。
			private const float DuckMusicFactor = 0.25f;

			private readonly Player player;
			// Player.Stop() 不会清 CurrentPlayerSource，判断“音乐在不在播”得看 PlayManager。
			private readonly PlayManager playManager;
			private readonly IAudioPassiveConsumer sink;
			private readonly string ffmpegPath;
			private readonly SemaphoreSlim speakGate = new SemaphoreSlim(1, 1);

			private readonly object sync = new object();
			private CancellationTokenSource? activeCts;
			private Process? ffmpeg;
			private long generation;

			/// <summary>
			/// 播报音量（0-100，与 <c>!volume</c> 同一套对数映射）。
			/// 人声不经过音乐音量链，所以需要自己的一份设定。
			/// </summary>
			public float Volume { get; set; } = 100f;
			// 人声需要 TimePipe 转起来才能出声。没音乐时它可能是暂停的，
			// 于是播报期间临时放开，最后一个播报结束后再按音乐状态收回去。
			// 具体引用计数由 Player 按 holder 维护：新闻播报轨也走同一套，
			// 两条轨同时说话时不会互相把对方顶掉。

			public TtsSpeaker(Player player, PlayManager playManager, IVoiceTarget target, string? ffmpegPath)
			{
				this.player = player;
				this.playManager = playManager;
				sink = target as IAudioPassiveConsumer
					?? throw new InvalidOperationException("语音目标不能接收直接写入，无法播报。");
				this.ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath;
			}

			public bool Busy { get { lock (sync) return activeCts != null; } }

			/// <summary>立即停掉当前播报，可在任意线程调用。音乐不受影响。</summary>
			public void Stop()
			{
				CancellationTokenSource? victim;
				lock (sync)
				{
					victim = activeCts;
					activeCts = null;
				}

				Interlocked.Increment(ref generation);
				try { victim?.Cancel(); } catch { }
				try { KillFfmpeg(); } catch { }
			}

			public Task<string> Speak(string text, string? voiceArg)
			{
				var voice = NormalizeVoice(voiceArg, out var fellBack);
				var body = NormalizeText(text);
				if (body.Length == 0)
					throw new InvalidOperationException("没有可朗读的文本。");
				if (body.Length > TtsMaxChars)
					body = body.Substring(0, TtsMaxChars);
				if (!sink.Active)
					throw new InvalidOperationException("bot 当前不发送语音（可能处于旁听或未订阅状态），无法播报。");

				var note = fellBack ? "；音色「" + voiceArg!.Trim() + "」未知，已用默认" : string.Empty;
				return SpeakCore(body, voice, note);
			}

			private async Task<string> SpeakCore(string text, string voice, string note)
			{
				Stop();
				var baseline = Interlocked.Read(ref generation);
				await speakGate.WaitAsync().ConfigureAwait(false);
				if (Interlocked.Read(ref generation) != baseline)
				{
					speakGate.Release();
					return "已打断。";
				}

				var cancel = new CancellationTokenSource();
				lock (sync) activeCts = cancel;
				Interlocked.Increment(ref generation);

				TtsSource? source = null;
				// 这条语音在 Player 里的身份：ducking 与 TimePipe 持有都按它登记。
				var holder = new object();
				var held = false;
				Task? synthTask = null;
				Stream? pcmOut = null;
				long synthPcmBytes = 0;
				try
				{
					// 流式合成：ffmpeg 从 stdin 读 24kHz/16bit/单声道 PCM，WebSocket 收到一帧就写一帧；
					// 转码后的 48kHz 立体声经 TtsSource 预读进队列，再并进 MergePipe 与音乐混音。
					var proc = StartFfmpegStream();
					lock (sync) ffmpeg = proc;

					var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					var musicOn = playManager.IsPlaying;
					// 人声增益取自播报音量；0-100 映射与 !volume 完全相同。
					var voiceGain = AudioValues.HumanVolumeToFactor(Volume);
					source = new TtsSource(proc.StandardOutput.BaseStream, voiceGain, () => done.TrySetResult(true));

					var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					pcmOut = proc.StandardInput.BaseStream;
					var pcmOutLocal = pcmOut;
					synthTask = Task.Run(async () =>
					{
						try
						{
							await SynthesizeStreaming(
								text, voice, pcmOutLocal,
								() => started.TrySetResult(true),
								n => Interlocked.Add(ref synthPcmBytes, n),
								cancel.Token).ConfigureAwait(false);
						}
						catch (OperationCanceledException) when (cancel.IsCancellationRequested)
						{
							started.TrySetCanceled();
							throw;
						}
						catch (Exception ex)
						{
							started.TrySetException(ex);
							throw;
						}
						finally
						{
							// 无论成败都放行等待者，并关闭 ffmpeg stdin 让它冲刷剩余输出后退出。
							started.TrySetResult(true);
							try { pcmOutLocal.Dispose(); } catch { }
						}
					});

					// 等 task-started：连接、凭据、模型与音色参数都在这一步校验。
					await started.Task.ConfigureAwait(false);
					cancel.Token.ThrowIfCancellationRequested();

					lock (sync)
					{
						if (activeCts != cancel || cancel.IsCancellationRequested)
							return "已打断。";

						// 挂入前用户可能刚按了 pause：这时挂上去只会静默播完，所以宁可明确拒绝。
						if (playManager.IsPlaying && player.Paused)
							return "音乐当前是暂停状态，先继续播放再播报。";
						// 并进混音管线：与音乐共用同一个时间轴与编码器，
						// 音乐继续按自己的节奏拉流，不会因为人声而停。
						player.MergePipe.Add(source);
						player.HoldTimePipeActive(holder, playManager.IsPlaying);
						// 无条件压低音乐：人声在播期间音乐都该让位，
						// 包括“播报开始后才开始放的音乐”。
						player.HoldMusicDucked(holder, DuckMusicFactor);
						held = true;
						Log.Info("ChatBridge: 人声并入混音（{0}，音量 {1:0.#}，流式 {2}，约 {3} 字）",
							musicOn ? "与音乐同时播放，音乐压低" : "当前无音乐",
							Volume, voice, text.Length);
					}

					// 上限按朗读时间粗估，实际由无进展检测兜底；超时 Task 故意不挂取消令牌，
					// 否则 Stop() 一取消，它也会变成“已完成”。
					var maxSeconds = Math.Max(30.0, text.Length / 3.0) + 30.0;
					var deadline = DateTime.UtcNow.AddSeconds(maxSeconds);
					var lastPcm = -1L;
					var lastProgressAt = DateTime.UtcNow;
					using (cancel.Token.Register(() => done.TrySetCanceled()))
					{
						while (true)
						{
							var tick = await Task.WhenAny(done.Task, Task.Delay(250)).ConfigureAwait(false);
							if (cancel.IsCancellationRequested)
								return "已打断。";
							if (tick == done.Task)
							{
								await done.Task.ConfigureAwait(false);
								break;
							}

							var pcmNow = Interlocked.Read(ref synthPcmBytes);
							if (pcmNow != lastPcm)
							{
								lastPcm = pcmNow;
								lastProgressAt = DateTime.UtcNow;
							}
							else if (DateTime.UtcNow - lastProgressAt > TimeSpan.FromSeconds(60) && !synthTask.IsCompleted)
								return "播报超时，已停止。";
							if (DateTime.UtcNow >= deadline)
								return "播报超时，已停止。";

							// 音乐 stop 会把 TimePipe 暂停，可能连人声一起按停。
							// 只有“音乐已经没了”才纠正。
							if (player.Paused && !playManager.IsPlaying)
								player.Paused = false;
							// 音乐还在播却被暂停 = 用户按了 pause。闸门关了人声也出不来，
							// 与其静默播完，不如明确中止。
							else if (player.Paused && playManager.IsPlaying)
								return "音乐已被暂停，播报已中止。";
						}
					}

					if (synthTask.IsFaulted)
					{
						var ex = synthTask.Exception?.GetBaseException();
						return "播报失败：" + (ex?.Message ?? "TTS 合成失败");
					}

					try
					{
						if (proc.HasExited && proc.ExitCode != 0)
							return "ffmpeg 转码失败（退出码 " + proc.ExitCode + "）。";
					}
					catch (Exception)
					{
						// 进程对象已被打断路径回收。
					}

					if (source != null)
						Log.Info("ChatBridge: 人声发送统计 已消费 {0} / ffmpeg 产出 {1} 字节（{2:0.0}%）",
							source.Consumed, source.Produced,
							source.Produced == 0 ? 0 : source.Consumed * 100.0 / source.Produced);

					var audioSeconds = Interlocked.Read(ref synthPcmBytes) / (double)(TtsSampleRate * 2);
					return "已播报（" + voice + "，" + audioSeconds.ToString("0.#") + " 秒" + note + "）。";
				}
				catch (OperationCanceledException)
				{
					return "已打断。";
				}
				catch (TimeoutException ex)
				{
					return "播报失败：" + ex.Message;
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "ChatBridge: TTS 播报异常");
					return "播报失败：" + ex.Message;
				}
				finally
				{
					lock (sync)
					{
						if (activeCts == cancel)
							activeCts = null;
					}

					try { cancel.Cancel(); } catch { }
					if (pcmOut != null)
					{
						try { pcmOut.Dispose(); } catch { }
					}
					if (source != null)
					{
						// 先摘出混音管线再关流：MergePipe 在下一轮 Read 时才会刷新快照，
						// 这期间旧快照仍可能读它，所以关闭必须是“返回 0”而不是抛异常。
						try { player.MergePipe.Remove(source); } catch { }
						source.Dispose();
					}
					if (held)
					{
						player.ReleaseMusicDucked(holder);
						player.ReleaseTimePipeActive(holder, playManager.IsPlaying);
					}

					Process? proc;
					lock (sync)
					{
						proc = ffmpeg;
						ffmpeg = null;
					}
					if (proc != null)
					{
						try { if (!proc.HasExited) proc.Kill(); } catch { }
						try { proc.Dispose(); } catch { }
					}

					if (synthTask != null)
					{
						try { await synthTask.ConfigureAwait(false); } catch { }
					}

					cancel.Dispose();
					speakGate.Release();
				}
			}

			private void KillFfmpeg()
			{
				Process? proc;
				lock (sync)
				{
					proc = ffmpeg;
					ffmpeg = null;
				}
				if (proc == null)
					return;
				try { if (!proc.HasExited) proc.Kill(); } catch { }
				try { proc.Dispose(); } catch { }
			}

			private Process StartFfmpegStream()
			{
				var psi = new ProcessStartInfo
				{
					FileName = ffmpegPath,
					RedirectStandardInput = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true,
				};

				// 百炼流式 TTS 的 pcm 是 24kHz/16bit/单声道裸流，没有容器头，从 stdin 持续写入。
				foreach (var arg in new[]
				{
					"-f", "s16le",
					"-ar", TtsSampleRate.ToString(CultureInfo.InvariantCulture),
					"-ac", "1",
					"-i", "pipe:0",
					"-ac", "2", "-ar", "48000", "-f", "s16le", "-acodec", "pcm_s16le", "pipe:1",
				})
					psi.ArgumentList.Add(arg);

				var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
				proc.ErrorDataReceived += (s, e) =>
				{
					if (!string.IsNullOrEmpty(e.Data))
						Log.Debug("ChatBridge TTS ffmpeg: {0}", e.Data);
				};
				if (!proc.Start())
					throw new InvalidOperationException("无法启动 ffmpeg。");
				proc.BeginErrorReadLine();
				return proc;
			}

			private static readonly TimeSpan TtsRecvTimeout = TimeSpan.FromSeconds(60);

			/// <summary>
			/// 百炼流式 TTS：WebSocket 双向流。run-task → task-started（触发 onStarted）
			/// → continue-task 送文本 + finish-task → 持续收二进制 PCM 帧写进 pcmOut → task-finished。
			/// </summary>
			private static async Task SynthesizeStreaming(
				string text, string voice, Stream pcmOut, Action onStarted, Action<int> onAudio, CancellationToken ct)
			{
				var key = ReadApiKey();
				var workspace = ReadWorkspace();
				var uri = new Uri(string.Format(CultureInfo.InvariantCulture, TtsWsTemplate, workspace));
				using var ws = new ClientWebSocket();
				ws.Options.SetRequestHeader("Authorization", "Bearer " + key);
				ws.Options.SetRequestHeader("user-agent", "ts3audiobot");
				using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
				{
					connect.CancelAfter(TtsSynthesizeTimeout);
					await ws.ConnectAsync(uri, connect.Token).ConfigureAwait(false);
				}

				var taskId = Guid.NewGuid().ToString("D");
				await SendTtsJson(ws, new Dictionary<string, object>
				{
					["header"] = new Dictionary<string, object>
					{
						["action"] = "run-task",
						["task_id"] = taskId,
						["streaming"] = "duplex",
					},
					["payload"] = new Dictionary<string, object>
					{
						["task_group"] = "audio",
						["task"] = "tts",
						["function"] = "SpeechSynthesizer",
						["model"] = TtsModel,
						["parameters"] = new Dictionary<string, object>
						{
							["text_type"] = "PlainText",
							["voice"] = voice,
							["format"] = "pcm",
							["sample_rate"] = TtsSampleRate,
						},
						["input"] = new Dictionary<string, object>(),
					},
				}, ct).ConfigureAwait(false);

				var buf = new byte[64 * 1024];
				var started = false;
				var finished = false;
				while (!finished)
				{
					var isBinary = false;
					using var textBuf = new MemoryStream();
					WebSocketReceiveResult res;
					do
					{
						using var recv = CancellationTokenSource.CreateLinkedTokenSource(ct);
						recv.CancelAfter(TtsRecvTimeout);
						try
						{
							res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), recv.Token).ConfigureAwait(false);
						}
						catch (OperationCanceledException) when (!ct.IsCancellationRequested)
						{
							throw new TimeoutException("TTS 服务响应超时。");
						}
						if (res.MessageType == WebSocketMessageType.Close)
							throw new InvalidOperationException("TTS 服务提前关闭了连接（" + ws.CloseStatus + "）。");
						if (res.MessageType == WebSocketMessageType.Binary)
						{
							isBinary = true;
							if (res.Count > 0)
							{
								await pcmOut.WriteAsync(buf, 0, res.Count, ct).ConfigureAwait(false);
								onAudio(res.Count);
							}
						}
						else if (res.Count > 0)
						{
							textBuf.Write(buf, 0, res.Count);
						}
					} while (!res.EndOfMessage);

					if (isBinary)
						continue;

					var json = Encoding.UTF8.GetString(textBuf.ToArray());
					var ev = TtsEventOf(json);
					if (ev == "task-started")
					{
						if (started)
							continue;
						started = true;
						onStarted();
						// 单次 ≤20000 字；调用方已把文本限制在 TtsMaxChars 以内，一次送完。
						await SendTtsJson(ws, new Dictionary<string, object>
						{
							["header"] = new Dictionary<string, object>
							{
								["action"] = "continue-task",
								["task_id"] = taskId,
								["streaming"] = "duplex",
							},
							["payload"] = new Dictionary<string, object>
							{
								["input"] = new Dictionary<string, object> { ["text"] = text },
							},
						}, ct).ConfigureAwait(false);
						await SendTtsJson(ws, new Dictionary<string, object>
						{
							["header"] = new Dictionary<string, object>
							{
								["action"] = "finish-task",
								["task_id"] = taskId,
								["streaming"] = "duplex",
							},
							["payload"] = new Dictionary<string, object>
							{
								["input"] = new Dictionary<string, object>(),
							},
						}, ct).ConfigureAwait(false);
					}
					else if (ev == "task-failed")
					{
						throw new InvalidOperationException("TTS 合成失败：" + TtsErrorOf(json));
					}
					else if (ev == "task-finished")
					{
						finished = true;
					}
				}

				try
				{
					using var close = new CancellationTokenSource(TimeSpan.FromSeconds(3));
					await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", close.Token).ConfigureAwait(false);
				}
				catch { }
			}

			private static async Task SendTtsJson(ClientWebSocket ws, object payload, CancellationToken ct)
			{
				var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
				await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct)
					.ConfigureAwait(false);
			}

			private static string? TtsEventOf(string json)
			{
				try { return JObject.Parse(json)["header"]?["event"]?.ToString(); }
				catch { return null; }
			}

			private static string TtsErrorOf(string json)
			{
				try
				{
					var header = JObject.Parse(json)["header"] as JObject;
					var code = header?["error_code"]?.ToString() ?? string.Empty;
					var msg = header?["error_message"]?.ToString() ?? string.Empty;
					var text = (code + " " + msg).Trim();
					if (text.Length > 0)
						return Truncate(text, 200);
				}
				catch { }
				return Truncate(json, 200);
			}

			private static string ReadApiKey()
			{
				var env = Environment.GetEnvironmentVariable("BAILIAN_API_KEY");
				if (string.IsNullOrWhiteSpace(env))
					env = Environment.GetEnvironmentVariable("DASHSCOPE_API_KEY");
				if (!string.IsNullOrWhiteSpace(env))
					return env.Trim();

				var cfg = ReadBailianConfig();
				var stored = cfg?["api_key"]?.ToString();
				if (!string.IsNullOrWhiteSpace(stored))
					return stored.Trim();

				throw new InvalidOperationException(
					"找不到百炼 API key（设置 BAILIAN_API_KEY 或 DASHSCOPE_API_KEY，或写入 " + BailianConfigFile + " 的 api_key）。");
			}

			private static string ReadWorkspace()
			{
				var cfg = ReadBailianConfig();
				var workspace = cfg?["workspace_id"]?.ToString();
				return string.IsNullOrWhiteSpace(workspace) ? TtsWorkspaceDefault : workspace.Trim();
			}

			private static JObject? ReadBailianConfig()
			{
				try
				{
					if (!File.Exists(BailianConfigFile))
						return null;
					return JObject.Parse(File.ReadAllText(BailianConfigFile));
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "ChatBridge: 读取百炼配置失败（{0}）", BailianConfigFile);
					return null;
				}
			}

			/// <summary>
			/// 音色名解析。未知音色不报错，降级成默认音色：播报是辅助功能，
			/// 用户随手写的名字（比如“低沉一点”“女”）不应该让整条播报失败。
			/// 降级事实写进返回文案，免得用户以为选中的是别的音色。
			/// 兼容旧别名：stella → 女声 loongstella_v3.1，tide → 男声 longanzhi_v3.1。
			/// </summary>
			private static string NormalizeVoice(string? voice, out bool fellBack)
			{
				fellBack = false;
				if (string.IsNullOrWhiteSpace(voice))
					return TtsDefaultVoice;

				switch (voice.Trim().ToLowerInvariant())
				{
				case "loongstella":
				case "loongstella_v3.1":
				case "stella":
				case "female":
				case "女":
				case "女声":
					return TtsDefaultVoice;
				case "longanzhi":
				case "longanzhi_v3.1":
				case "tide":
				case "male":
				case "男":
				case "男声":
					return TtsMaleVoice;
				default:
					fellBack = true;
					Log.Info("ChatBridge: 未知音色「{0}」，降级为默认 {1}", voice, TtsDefaultVoice);
					return TtsDefaultVoice;
				}
			}

			/// <summary>去掉代码块与 Markdown 记号，把换行压成句号，避免念出一堆符号。</summary>
			private static string NormalizeText(string? text)
			{
				if (string.IsNullOrWhiteSpace(text))
					return string.Empty;
				text = CodeBlock.Replace(text, " 代码略 ");
				text = MarkdownLink.Replace(text, "$1");
				text = MarkdownMarks.Replace(text, string.Empty);
				text = LineBreaks.Replace(text, "。");
				return text.Trim();
			}

			public void Dispose()
			{
				try { Stop(); } catch { }
				speakGate.Dispose();
			}

			/// <summary>
			/// 把 ffmpeg 的 stdout 变成一条非阻塞音源。
			///
			/// 后台线程持续预读进环形队列，Read 只做内存拷贝：队列空就返回 0。
			/// 这一点是“人声不阻塞音乐”的核心 —— MergePipe 对返回 0 的源直接跳过，
			/// 音乐照常按自己的节奏读，人声只能“少给一拍”，不能“卡住别人”。
			/// </summary>
			private sealed class TtsSource : IAudioPassiveProducer
			{
				// 预读上限：约 40 秒的 48k/16bit/立体声。超过就让人声线程等，
				// 而不是无限吃内存。
				private const int MaxPending = 8 * 1024 * 1024;
				private const int ReadChunk = 64 * 1024;

				private readonly Stream stream;
				private readonly Action onEnd;
				private readonly float gain;
				private readonly Thread readerThread;
				private readonly object queueLock = new object();

				private byte[] queue = new byte[256 * 1024];
				private int head;
				private int tail;
				private volatile bool eof;
				private volatile bool disposed;
				private int ended;
				private long consumed;
				private long produced;

				public TtsSource(Stream stream, float gain, Action onEnd)
				{
					this.stream = stream;
					this.gain = gain;
					this.onEnd = onEnd;
					readerThread = new Thread(ReadLoop)
					{
						IsBackground = true,
						Name = "ts3ab-tts-reader",
					};
					readerThread.Start();
				}

				private void ReadLoop()
				{
					var chunk = new byte[ReadChunk];
					try
					{
						while (!disposed)
						{
							int read;
							try { read = stream.Read(chunk, 0, chunk.Length); }
							catch { break; }
							if (read <= 0)
								break;
							Append(chunk, read);
						}
					}
					finally
					{
						eof = true;
					}
				}

				private void Append(byte[] data, int count)
				{
					while (!disposed)
					{
						lock (queueLock)
						{
							if (tail - head + count <= MaxPending)
							{
								if (tail + count > queue.Length)
								{
									// 先把 [head,tail) 挪到数组开头；挪不动就只能扩容。
									var live = tail - head;
									if (live + count > queue.Length)
									{
										var bigger = new byte[Math.Max(queue.Length * 2, live + count)];
										Buffer.BlockCopy(queue, head, bigger, 0, live);
										queue = bigger;
									}
									else
									{
										Buffer.BlockCopy(queue, head, queue, 0, live);
									}
									head = 0;
									tail = live;
								}
								Buffer.BlockCopy(data, 0, queue, tail, count);
								tail += count;
								Interlocked.Add(ref produced, count);
								return;
							}
						}
						Thread.Sleep(10);
					}
				}

				/// <summary>已被混音管线取走的字节数。</summary>
				public long Consumed => Interlocked.Read(ref consumed);
				/// <summary>ffmpeg 已产出的字节数。</summary>
				public long Produced => Interlocked.Read(ref produced);

				public int Read(byte[] buffer, int offset, int length, out Meta? meta)
				{
					meta = null;

					int take;
					lock (queueLock)
					{
						var available = tail - head;
						if (available > 0)
						{
							take = Math.Min(available, length);
							// 按 16bit 对齐，避免把一个样本劈成两半。
							take &= ~1;
							if (take <= 0)
								return 0;
							ApplyGain(queue, head, buffer, offset, take, gain);
							head += take;
							if (head == tail)
								head = tail = 0;
							Interlocked.Add(ref consumed, take);
							return take;
						}
					}

					// 队列空：立刻返回 0，绝不阻塞等待。播完了就通知上层。
					if (eof && Interlocked.Exchange(ref ended, 1) == 0)
						onEnd();
					return 0;
				}

				private static void ApplyGain(byte[] src, int srcOffset, byte[] dst, int dstOffset, int count, float gain)
				{
					if (Math.Abs(gain - 1f) < 0.001f)
					{
						Buffer.BlockCopy(src, srcOffset, dst, dstOffset, count);
						return;
					}

					for (var i = 0; i + 1 < count; i += 2)
					{
						var sample = (short)(src[srcOffset + i] | (src[srcOffset + i + 1] << 8));
						var value = (int)(sample * gain);
						if (value > short.MaxValue) value = short.MaxValue;
						else if (value < short.MinValue) value = short.MinValue;
						dst[dstOffset + i] = (byte)value;
						dst[dstOffset + i + 1] = (byte)(value >> 8);
					}
				}

				public void Dispose()
				{
					disposed = true;
					try { stream.Dispose(); } catch { }
					// 读线程可能正卡在 Sleep 背压里，最多等一小会儿，不 Join 太久。
					try { readerThread.Join(TimeSpan.FromSeconds(1)); } catch { }
				}
			}
		}

		/// <summary>
		/// 只用来向命令系统宣告一个 right 名，不带任何可调用命令。
		/// 这样 rights.toml 里的通配符能展开到它，而聊天里看不到多余命令。
		/// </summary>
		private sealed class RightsBag : ICommandBag
		{
			public IReadOnlyCollection<BotCommand> BagCommands { get; } = Array.Empty<BotCommand>();
			public IReadOnlyCollection<string> AdditionalRights { get; }

			public RightsBag(params string[] rights) => AdditionalRights = rights;
		}
	}

	/// <summary>ChatBridge.settings.json 的磁盘格式。缺失字段保留默认值。</summary>
	internal sealed class ChatBridgeSettingsFile
	{
		public float TtsVolume { get; set; } = 100f;

		/// <summary>
		/// 用户设过的音乐音量。null 表示从未调过，启动时沿用 bot.toml 的默认值；
		/// 不写 null 到文件里，保持文件干净。
		/// </summary>
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public float? MusicVolume { get; set; }
	}
}
