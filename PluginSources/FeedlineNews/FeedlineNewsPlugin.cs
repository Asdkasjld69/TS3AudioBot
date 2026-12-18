// FeedlineNews — TS3AudioBot 插件
//
// 独立的“新闻语音轨道”：
//   feedlined (HTTP webhook) -> 本插件队列 -> 百炼流式 TTS（WebSocket）合成
//   -> ffmpeg 转 48kHz/16bit/立体声 PCM -> 并入 Player.MergePipe 与音乐混音。
//
// 与 ChatBridge 的 TTS 轨道上下游一致：
//   上游  百炼流式 TTS（qwen-audio-3.1-tts-flash，24kHz/16bit/单声道 PCM）+ ffmpeg 转码；
//   下游  非阻塞 IAudioPassiveProducer 作为额外音源并入 MergePipe，
//         用 Player.HoldTimePipeActive / HoldMusicDucked 共享持有计数；
//   音量  每次播报前读取 ChatBridge.settings.json 的 TtsVolume
//         （即 tts volume / !ttsvolume 那一份），两条语音轨完全一致。
//
// 只允许一个导出的 IBotPlugin 类型，其余辅助类型全部嵌套私有。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using TS3AudioBot;
using TS3AudioBot.Audio;
using TS3AudioBot.CommandSystem;
using TS3AudioBot.Config;
using TS3AudioBot.Plugins;
using TSLib;
using TSLib.Audio;

namespace FeedlineNews
{
	public sealed class FeedlineNewsPlugin : IBotPlugin
	{
		private static readonly Logger Log = PluginExtensions.GetLogger();

		private const string SettingsFileName = "FeedlineNews.settings.json";
		private const string ChatBridgeSettingsFileName = "ChatBridge.settings.json";
		private const string FeedlineConfigFile = "/etc/feedline/config.json";
		private const int ReadChunk = 64 * 1024;
		// 与 ChatBridge.TtsSpeaker 相同的音乐压低系数，保持听感一致。
		private const float DefaultDuckMusicFactor = 0.25f;
		// 朗读人声期间背景提示音（片头/循环/片尾）的压低系数，避免盖过人声。
		private const float DefaultCueSpeechDuckFactor = 0.25f;
		// 新闻播报提示音按北京时间分为四个时段：
		//   06:00–12:00 早间 / 12:00–18:00 午间 / 18:00–24:00 晚间 / 24:00–06:00 夜间。
		// 夜间时段（次日 00:00–06:00）使用 Late News Bed 曲目。
		private const string DefaultMorningStart = "06:00";
		private const string DefaultMorningEnd = "12:00";
		private const string DefaultMiddayStart = "12:00";
		private const string DefaultMiddayEnd = "18:00";
		private const string DefaultEveningStart = "18:00";
		private const string DefaultEveningEnd = "00:00";
		private const string DefaultNightStart = "00:00";
		private const string DefaultNightEnd = "06:00";
		private const string BreakingNewsIntro = "/mystorage/audio/Breaking_News_Brief_intro.mp3";
		private const string BreakingNewsLoop = "/mystorage/audio/Breaking_News_Brief_loop.mp3";
		private const string BreakingNewsOutro = "/mystorage/audio/Breaking_News_Brief_outro.mp3";
		private const string BreezyBulletinIntro = "/mystorage/audio/Breezy_Bulletin_intro.mp3";
		private const string BreezyBulletinLoop = "/mystorage/audio/Breezy_Bulletin_loop.mp3";
		private const string BreezyBulletinOutro = "/mystorage/audio/Breezy_Bulletin_outro.mp3";
		private const string NightNewsIntro = "/mystorage/audio/Night_News_Brief_intro.mp3";
		private const string NightNewsLoop = "/mystorage/audio/Night_News_Brief_loop.mp3";
		private const string NightNewsOutro = "/mystorage/audio/Night_News_Brief_outro.mp3";
		private const string LateNewsBedIntro = "/mystorage/audio/Late_News_Bed_intro.mp3";
		private const string LateNewsBedLoop = "/mystorage/audio/Late_News_Bed_loop.mp3";
		private const string LateNewsBedOutro = "/mystorage/audio/Late_News_Bed_outro.mp3";
		// 北京时间固定 UTC+8（不随服务器时区/夏令时变化）。
		private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
		// 最后一条人声结束前多久开始交叉淡入到片尾（秒）。
		private const double OutroFadeLeadSeconds = 0.5;
		// 背景提示音统一解码成 48kHz / 16bit / 立体声 PCM（帧对齐）。
		private const int PcmFrameBytes = 4;
		private const int PcmBytesPerSecond = 48000 * 2 * 2;

		// ── 百炼流式 TTS（与 ChatBridge 同一模型、音色与凭据）──
		// qwen-audio-3.1-tts-flash 通过 WebSocket 双向流式合成：
		// run-task → task-started → continue-task 送文本 → finish-task → 二进制音频帧边收边喂 ffmpeg。
		private const string TtsModel = "qwen-audio-3.1-tts-flash";
		private const string TtsDefaultVoice = "loongstella_v3.1";
		private const string TtsMaleVoice = "longanzhi_v3.1";
		private const string TtsWsTemplate = "wss://{0}.cn-beijing.maas.aliyuncs.com/api-ws/v1/inference";
		private const string TtsWorkspaceDefault = "ws-5funx2r03o1ysyuq";
		private const int TtsSampleRate = 24000;
		private const int TtsMaxChars = 1000;
		private static readonly TimeSpan TtsSynthesizeTimeout = TimeSpan.FromSeconds(30);
		private static readonly TimeSpan TtsRecvTimeout = TimeSpan.FromSeconds(60);
		private static readonly string BailianConfigFile =
			Path.Combine("/var/lib/ts3ab-codewhale", ".bailian", "config.json");

		private readonly Player player;
		private readonly PlayManager playManager;
		private readonly TSLib.Full.Book.Connection book;
		private readonly IAudioPassiveConsumer sink;
		private readonly string ffmpegPath;
		private readonly string settingsFile;
		private readonly string chatBridgeSettingsFile;

		private PluginSettings settings = new PluginSettings();
		private readonly object settingsLock = new object();
		private readonly object saveLock = new object();
		// 每个时段下一次播报要用的曲组下标（按 TimeSlotSettings 实例记录，仅内存，重启从第一组开始）。
		private readonly Dictionary<TimeSlotSettings, int> cueCursor = new Dictionary<TimeSlotSettings, int>();

		// 待播报队列：LinkedList 便于在容量不足时从“新”的一端丢（保留旧条目，
		// 保持从旧到新的朗读顺序）。所有访问都在 queueLock 下进行。
		private readonly object queueLock = new object();
		private readonly LinkedList<Announcement> queue = new LinkedList<Announcement>();
		private int queueCapacity = 50;
		private bool queueClosed;
		private CancellationTokenSource? cts;
		private TcpListener? listener;
		private Thread? httpThread;
		private Thread? workerThread;
		private int initialized;
		private volatile string hookToken = string.Empty;

		// 共享音量缓存：ChatBridge.settings.json 偶尔读失败时沿用上一个有效值。
		private readonly object volumeLock = new object();
		private float cachedTtsVolume = 100f;

		// 片头 / 循环 / 片尾提示音：每场播报按当前时段的曲目组（Intro/Loop/Outro 一组）
		// 现解码，播完即释放 PCM，不跨播报常驻内存。
		private sealed class CueSet
		{
			public byte[]? Intro;
			public byte[]? Loop;
			public byte[]? Outro;
		}

		public FeedlineNewsPlugin(Player player, PlayManager playManager, IVoiceTarget target, ConfRoot confRoot, TSLib.Full.Book.Connection book)
		{
			this.player = player ?? throw new ArgumentNullException(nameof(player));
			this.playManager = playManager ?? throw new ArgumentNullException(nameof(playManager));
			this.book = book ?? throw new ArgumentNullException(nameof(book));
			sink = target as IAudioPassiveConsumer
				?? throw new InvalidOperationException("语音目标不能接收直接写入，无法播报新闻。");
			var ffmpeg = confRoot?.Tools?.Ffmpeg?.Path?.Value;
			ffmpegPath = string.IsNullOrWhiteSpace(ffmpeg) ? "ffmpeg" : ffmpeg;
			settingsFile = Path.Combine(PluginDir(confRoot), SettingsFileName);
			chatBridgeSettingsFile = Path.Combine(PluginDir(confRoot), ChatBridgeSettingsFileName);
		}

		public void Initialize()
		{
			if (Interlocked.Exchange(ref initialized, 1) != 0)
				return;

			LoadSettings();
			hookToken = ResolveHookToken();
			queueCapacity = Math.Max(1, settings.MaxQueue);
			lock (queueLock)
			{
				queue.Clear();
				queueClosed = false;
			}
			cts = new CancellationTokenSource();

			StartHttpServer();

			workerThread = new Thread(WorkerLoop)
			{
				IsBackground = true,
				Name = "FeedlineNews-worker",
			};
			workerThread.Start();

			Log.Info("FeedlineNews 已启用：webhook {0}，流式 TTS {1}（语音 {2}），队列上限 {3}",
				settings.Listen + settings.Path, TtsModel, settings.Voice, settings.MaxQueue);
		}

		public void Dispose()
		{
			if (Interlocked.Exchange(ref initialized, 0) == 0)
				return;

			try { cts?.Cancel(); } catch { }
			try { listener?.Stop(); } catch { }
			lock (queueLock)
			{
				queueClosed = true;
				Monitor.PulseAll(queueLock);
			}
			try { httpThread?.Join(TimeSpan.FromSeconds(1)); } catch { }
			try { workerThread?.Join(TimeSpan.FromSeconds(3)); } catch { }
			try { listener = null; } catch { }
			try { cts?.Dispose(); } catch { }
			Log.Info("FeedlineNews 已停用");
		}

		private static string PluginDir(ConfRoot? confRoot)
		{
			var dir = confRoot?.Plugins?.Path?.Value;
			if (string.IsNullOrWhiteSpace(dir))
				dir = "plugin";
			if (!Path.IsPathRooted(dir))
				dir = Path.Combine(Directory.GetCurrentDirectory(), dir);
			return dir;
		}

		// ── 配置 ───────────────────────────────────────────────────────────

		private sealed class PluginSettings
		{
			public string Listen { get; set; } = "127.0.0.1:9000";
			public string Path { get; set; } = "/feedline-hook";
			/// <summary>webhook 鉴权 token；为空时尝试从 /etc/feedline/config.json 的 hook 头继承。</summary>
			public string Token { get; set; } = string.Empty;
			/// <summary>百炼 TTS 音色：loongstella（女声，默认）或 longanzhi（龙安智男声）。</summary>
			public string Voice { get; set; } = TtsDefaultVoice;
			public float DuckMusicFactor { get; set; } = DefaultDuckMusicFactor;
			/// <summary>朗读人声期间背景提示音的压低系数（1 = 不压低）。</summary>
			public float CueSpeechDuckFactor { get; set; } = DefaultCueSpeechDuckFactor;
			public int MaxQueue { get; set; } = 50;
			public int MaxTitleChars { get; set; } = 200;
			/// <summary>时段列表：每个时段一段北京时间时间窗 + 该时段的提示音曲目组列表。</summary>
			/// <remarks>Replace：反序列化时替换默认列表，避免向默认四时段后面追加导致重复。</remarks>
			[JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
			public List<TimeSlotSettings> TimeSlots { get; set; } = CreateDefaultTimeSlots();
			/// <summary>片头开始播放后等待多少秒再开始朗读第一条新闻。</summary>
			public double CueIntroDelaySeconds { get; set; } = 12.0;

			private static CueSetSettings BreakingNewsSet() => new CueSetSettings
			{
				Name = "BreakingNewsBrief",
				Intro = BreakingNewsIntro,
				Loop = BreakingNewsLoop,
				Outro = BreakingNewsOutro,
			};

			private static CueSetSettings BreezyBulletinSet() => new CueSetSettings
			{
				Name = "BreezyBulletin",
				Intro = BreezyBulletinIntro,
				Loop = BreezyBulletinLoop,
				Outro = BreezyBulletinOutro,
			};

			private static CueSetSettings NightNewsSet() => new CueSetSettings
			{
				Name = "NightNewsBrief",
				Intro = NightNewsIntro,
				Loop = NightNewsLoop,
				Outro = NightNewsOutro,
			};

			private static CueSetSettings LateNewsBedSet() => new CueSetSettings
			{
				Name = "LateNewsBed",
				Intro = LateNewsBedIntro,
				Loop = LateNewsBedLoop,
				Outro = LateNewsBedOutro,
			};

			internal static List<TimeSlotSettings> CreateDefaultTimeSlots() => new List<TimeSlotSettings>
			{
				new TimeSlotSettings
				{
					Name = "morning",
					StartTime = DefaultMorningStart,
					EndTime = DefaultMorningEnd,
					Voice = "longanzhi",
					CueSets = { BreakingNewsSet() },
				},
				new TimeSlotSettings
				{
					Name = "midday",
					StartTime = DefaultMiddayStart,
					EndTime = DefaultMiddayEnd,
					CueSets = { BreezyBulletinSet() },
				},
				new TimeSlotSettings
				{
					Name = "evening",
					StartTime = DefaultEveningStart,
					EndTime = DefaultEveningEnd,
					Voice = "longanzhi",
					CueSets = { NightNewsSet() },
				},
				new TimeSlotSettings
				{
					Name = "night",
					StartTime = DefaultNightStart,
					EndTime = DefaultNightEnd,
					CueSets = { LateNewsBedSet() },
				},
			};
		}

		/// <summary>一个时段：北京时间时间窗 + 曲目组列表（今后可在时段内放多组曲目切换）。</summary>
		private sealed class TimeSlotSettings
		{
			public string Name { get; set; } = string.Empty;
			/// <summary>生效开始时间（北京时间 HH:mm）；与 EndTime 都为空表示全天（作为默认时段）。</summary>
			public string StartTime { get; set; } = string.Empty;
			/// <summary>生效结束时间（北京时间 HH:mm），可跨午夜（如 18:00 → 00:00）。</summary>
			public string EndTime { get; set; } = string.Empty;
			/// <summary>该时段用的 TTS 音色；为空时继承全局 Voice。</summary>
			public string Voice { get; set; } = string.Empty;
			/// <summary>时段内曲目组列表：每项一组 Intro/Loop/Outro 三段落。</summary>
			public List<CueSetSettings> CueSets { get; set; } = new List<CueSetSettings>();
		}

		/// <summary>一组提示音曲目：片头 / 循环 / 片尾三段落。</summary>
		private sealed class CueSetSettings
		{
			public string Name { get; set; } = string.Empty;
			public string Intro { get; set; } = string.Empty;
			public string Loop { get; set; } = string.Empty;
			public string Outro { get; set; } = string.Empty;
		}

		private void LoadSettings()
		{
			try
			{
				if (!File.Exists(settingsFile))
					return;
				var loaded = JsonConvert.DeserializeObject<PluginSettings>(File.ReadAllText(settingsFile));
				if (loaded == null)
					return;
				if (!string.IsNullOrWhiteSpace(loaded.Listen)) settings.Listen = loaded.Listen.Trim();
				if (!string.IsNullOrWhiteSpace(loaded.Path)) settings.Path = loaded.Path.Trim();
				if (loaded.Token != null) settings.Token = loaded.Token.Trim();
				var voice = NormalizeVoice(loaded.Voice, out var voiceFellBack);
				settings.Voice = voice;
				if (voiceFellBack)
					Log.Info("FeedlineNews: 未知音色「{0}」，降级为默认 {1}", loaded.Voice, TtsDefaultVoice);
				if (loaded.DuckMusicFactor > 0 && loaded.DuckMusicFactor <= 1) settings.DuckMusicFactor = loaded.DuckMusicFactor;
				if (loaded.CueSpeechDuckFactor > 0 && loaded.CueSpeechDuckFactor <= 1) settings.CueSpeechDuckFactor = loaded.CueSpeechDuckFactor;
				if (loaded.MaxQueue >= 1) settings.MaxQueue = loaded.MaxQueue;
				if (loaded.MaxTitleChars >= 20) settings.MaxTitleChars = loaded.MaxTitleChars;
				if (loaded.TimeSlots != null && loaded.TimeSlots.Count > 0)
				{
					var slots = new List<TimeSlotSettings>();
					foreach (var s in loaded.TimeSlots)
					{
						if (s == null) continue;
						var slotName = string.IsNullOrWhiteSpace(s.Name) ? slots.Count.ToString(CultureInfo.InvariantCulture) : s.Name.Trim();
						var cueSets = new List<CueSetSettings>();
						if (s.CueSets != null)
						{
							foreach (var c in s.CueSets)
							{
								if (c == null) continue;
								if (string.IsNullOrWhiteSpace(c.Intro) || string.IsNullOrWhiteSpace(c.Loop) || string.IsNullOrWhiteSpace(c.Outro))
									continue;
								cueSets.Add(new CueSetSettings
								{
									Name = string.IsNullOrWhiteSpace(c.Name) ? cueSets.Count.ToString(CultureInfo.InvariantCulture) : c.Name.Trim(),
									Intro = c.Intro.Trim(),
									Loop = c.Loop.Trim(),
									Outro = c.Outro.Trim(),
								});
							}
						}
						if (cueSets.Count == 0)
						{
							Log.Warn("FeedlineNews: 时段「{0}」没有可用的提示音曲目，已忽略", slotName);
							continue;
						}
						slots.Add(new TimeSlotSettings
						{
							Name = slotName,
							StartTime = (s.StartTime ?? string.Empty).Trim(),
							EndTime = (s.EndTime ?? string.Empty).Trim(),
							Voice = string.IsNullOrWhiteSpace(s.Voice) ? string.Empty : NormalizeVoice(s.Voice, out _),
							CueSets = cueSets,
						});
					}
					if (slots.Count > 0)
					{
						lock (settingsLock)
						{
							settings.TimeSlots = slots;
							cueCursor.Clear();
						}
					}
				}
				if (loaded.CueIntroDelaySeconds >= 0 && loaded.CueIntroDelaySeconds <= 300)
					settings.CueIntroDelaySeconds = loaded.CueIntroDelaySeconds;
				Log.Info("FeedlineNews: 已载入设置 {0}", settingsFile);
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: 读不到设置 {0}，使用默认值", settingsFile);
			}
		}

		/// <summary>
		/// webhook token 解析：插件设置优先；否则尝试从 feedline 配置里找到指向
		/// 本插件监听地址的 hook，取它的 X-Bot-Token 头，避免两处配置漂移。
		/// </summary>
		private string ResolveHookToken()
		{
			if (settings.Token.Length > 0)
				return settings.Token;
			try
			{
				if (!File.Exists(FeedlineConfigFile))
					return string.Empty;
				var root = JObject.Parse(File.ReadAllText(FeedlineConfigFile));
				var hooks = root["service"]?["hooks"] as JArray;
				if (hooks == null)
					return string.Empty;
				var selfHostPort = settings.Listen.Trim();
				foreach (var h in hooks)
				{
					var url = h["url"]?.ToString() ?? string.Empty;
					if (url.IndexOf(selfHostPort, StringComparison.OrdinalIgnoreCase) < 0
						&& url.IndexOf(':' + PortOf(settings.Listen).ToString(CultureInfo.InvariantCulture) + '/',
							StringComparison.Ordinal) < 0)
						continue;
					var headers = h["headers"] as JObject;
					if (headers == null)
						continue;
					foreach (var kv in headers)
					{
						if (kv.Key.Equals("X-Bot-Token", StringComparison.OrdinalIgnoreCase)
							|| kv.Key.Equals("X-Feedline-Hook-Token", StringComparison.OrdinalIgnoreCase))
						{
							var t = kv.Value?.ToString()?.Trim() ?? string.Empty;
							if (t.Length > 0)
								return t;
						}
					}
				}
			}
			catch (Exception ex)
			{
				Log.Debug(ex, "FeedlineNews: 从 {0} 继承 hook token 失败", FeedlineConfigFile);
			}
			return string.Empty;
		}

		private static int PortOf(string listen)
		{
			var idx = listen.LastIndexOf(':');
			if (idx >= 0 && int.TryParse(listen.Substring(idx + 1), NumberStyles.Integer,
				CultureInfo.InvariantCulture, out var port))
				return port;
			return 9000;
		}

		// ── webhook HTTP 服务 ─────────────────────────────────────────────

		private void StartHttpServer()
		{
			try
			{
				var listen = settings.Listen;
				var idx = listen.LastIndexOf(':');
				var host = idx > 0 ? listen.Substring(0, idx) : "127.0.0.1";
				var portStr = idx >= 0 ? listen.Substring(idx + 1) : listen;
				if (!int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
					|| port < 1 || port > 65535)
					throw new InvalidOperationException("Listen 地址无效：" + listen);
				if (!IPAddress.TryParse(host, out var ip))
					ip = IPAddress.Loopback;

				listener = new TcpListener(ip, port);
				listener.Start();
				var ct = cts!.Token;
				httpThread = new Thread(() => HttpLoop(listener, ct))
				{
					IsBackground = true,
					Name = "FeedlineNews-http",
				};
				httpThread.Start();
				Log.Info("FeedlineNews webhook: http://{0}:{1}{2}（鉴权：{3}）",
					host, port, settings.Path, hookToken.Length > 0 ? "X-Bot-Token / Bearer" : "关闭");
			}
			catch (Exception ex)
			{
				Log.Error(ex, "FeedlineNews: webhook 监听 {0} 启动失败", settings.Listen);
				listener = null;
			}
		}

		private void HttpLoop(TcpListener l, CancellationToken ct)
		{
			while (!ct.IsCancellationRequested)
			{
				TcpClient client;
				try
				{
					client = l.AcceptTcpClient();
				}
				catch (ObjectDisposedException) { break; }
				catch (SocketException) when (ct.IsCancellationRequested) { break; }
				catch (Exception ex)
				{
					Log.Debug(ex, "FeedlineNews: accept 失败");
					continue;
				}
				ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
			}
		}

		private sealed class HttpRequestData
		{
			public string Method = string.Empty;
			public string Path = string.Empty;
			public Dictionary<string, string> Headers =
				new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			public byte[] Body = Array.Empty<byte>();
		}

		private void HandleClient(TcpClient client)
		{
			using (client)
			{
				try
				{
					client.ReceiveTimeout = 5000;
					client.SendTimeout = 5000;
					var stream = client.GetStream();
					var req = ReadHttpRequest(stream);
					if (req == null)
					{
						SendJson(stream, 400, "Bad Request", "{\"ok\":false,\"error\":\"bad request\"}");
						return;
					}
					if (!req.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
						|| !req.Path.Equals(settings.Path, StringComparison.Ordinal))
					{
						SendJson(stream, 404, "Not Found", "{\"ok\":false,\"error\":\"not found\"}");
						return;
					}
					if (!Authorized(req))
					{
						SendJson(stream, 401, "Unauthorized", "{\"ok\":false,\"error\":\"unauthorized\"}");
						return;
					}
					var bodyText = Encoding.UTF8.GetString(req.Body);
					var result = HandleHook(bodyText);
					SendJson(stream, 200, "OK", result);
				}
				catch (Exception ex)
				{
					Log.Debug(ex, "FeedlineNews: 处理 webhook 连接失败");
				}
			}
		}

		private bool Authorized(HttpRequestData req)
		{
			if (hookToken.Length == 0)
				return true;
			foreach (var kv in req.Headers)
			{
				var v = kv.Value.Trim();
				if (kv.Key.Equals("X-Bot-Token", StringComparison.OrdinalIgnoreCase) && v == hookToken)
					return true;
				if (kv.Key.Equals("X-Feedline-Hook-Token", StringComparison.OrdinalIgnoreCase) && v == hookToken)
					return true;
				if (kv.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
				{
					if (v.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
						&& v.Substring(7).Trim() == hookToken)
						return true;
				}
			}
			return false;
		}

		private static HttpRequestData? ReadHttpRequest(NetworkStream stream)
		{
			var header = new List<byte>(1024);
			var one = new byte[1];
			while (header.Count < 32768)
			{
				var n = stream.Read(one, 0, 1);
				if (n <= 0)
					return null;
				header.Add(one[0]);
				var c = header.Count;
				if (c >= 4 && header[c - 4] == (byte)'\r' && header[c - 3] == (byte)'\n'
					&& header[c - 2] == (byte)'\r' && header[c - 1] == (byte)'\n')
					break;
			}
			if (header.Count < 4)
				return null;
			var headText = Encoding.UTF8.GetString(header.ToArray(), 0, header.Count - 4);
			var lines = headText.Split(new[] { "\r\n" }, StringSplitOptions.None);
			if (lines.Length == 0)
				return null;
			var first = lines[0].Split(' ');
			if (first.Length < 2)
				return null;
			var req = new HttpRequestData
			{
				Method = first[0],
				Path = first[1].Split('?')[0],
			};
			for (var i = 1; i < lines.Length; i++)
			{
				var colon = lines[i].IndexOf(':');
				if (colon <= 0)
					continue;
				req.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
			}
			var contentLength = 0;
			if (req.Headers.TryGetValue("Content-Length", out var lenStr))
				int.TryParse(lenStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
			contentLength = Math.Max(0, Math.Min(contentLength, 2 * 1024 * 1024));
			if (contentLength > 0)
			{
				var body = new byte[contentLength];
				var read = 0;
				while (read < contentLength)
				{
					var n = stream.Read(body, read, contentLength - read);
					if (n <= 0)
						break;
					read += n;
				}
				if (read != contentLength)
					Array.Resize(ref body, read);
				req.Body = body;
			}
			return req;
		}

		private static void SendJson(NetworkStream stream, int code, string reason, string json)
		{
			var body = Encoding.UTF8.GetBytes(json);
			var head = "HTTP/1.1 " + code.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n"
				+ "Content-Type: application/json; charset=utf-8\r\n"
				+ "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n"
				+ "Connection: close\r\n"
				+ "Cache-Control: no-store\r\n\r\n";
			var headBytes = Encoding.UTF8.GetBytes(head);
			try
			{
				stream.Write(headBytes, 0, headBytes.Length);
				stream.Write(body, 0, body.Length);
				stream.Flush();
			}
			catch { /* client gone */ }
		}

		private string HandleHook(string bodyText)
		{
			JObject root;
			try
			{
				root = JObject.Parse(bodyText);
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: webhook 请求体不是合法 JSON");
				return "{\"ok\":false,\"error\":\"bad json\"}";
			}
			var ev = root["event"]?.ToString() ?? string.Empty;
			if (ev != "items.new")
				return "{\"ok\":true,\"ignored\":\"" + ev.Replace("\"", string.Empty) + "\"}";

			var sourceName = root["source"]?["name"]?.ToString() ?? string.Empty;
			var sourceLang = root["source"]?["lang"]?.ToString() ?? string.Empty;
			var queued = 0;
			var dropped = 0;
			var received = 0;
			if (root["items"] is JArray items)
			{
				received = items.Count;
				// 播报顺序：同一批新条目按 ts 从旧到新（升序）。feedlined 已经排好序，
				// 这里再按 ts 稳定排序一次，防止别处推来的事件顺序不对。
				// 没有 ts 的条目按 ts=0 排在最前（保持相对顺序），与 feedlined 一致。
				var ordered = new List<Tuple<long, int, JToken>>(items.Count);
				for (var i = 0; i < items.Count; i++)
				{
					var it = items[i];
					long ts = 0;
					var tsTok = it["ts"];
					if (tsTok != null && tsTok.Type == JTokenType.Integer)
						ts = tsTok.Value<long>();
					else if (tsTok != null)
						long.TryParse(tsTok.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ts);
					ordered.Add(Tuple.Create(ts, i, it));
				}
				ordered.Sort((a, b) =>
				{
					if (a.Item1 != b.Item1) return a.Item1.CompareTo(b.Item1);
					return a.Item2.CompareTo(b.Item2);
				});
				// 先整理成 Announcement 列表（已按 ts 从旧到新），再一次性入队：
				// 剩余容量不够时，丢掉列表尾部（最新的），保留较旧的条目先念。
				var batch = new List<Announcement>(ordered.Count);
				foreach (var entry in ordered)
				{
					var it = entry.Item3;
					var title = it["title"]?.ToString() ?? string.Empty;
					title = NormalizeTitle(title);
					if (title.Length == 0)
						continue;
					// feedlined 多源混排批次顶层 source 为「全部」，每个条目自带
					// source_name / source_id；优先用条目自己的来源名。
					var itemSource = it["source_name"]?.ToString();
					if (string.IsNullOrWhiteSpace(itemSource))
						itemSource = sourceName;
					batch.Add(new Announcement
					{
						Title = title,
						Lang = sourceLang,
						SourceName = itemSource!,
						Ts = entry.Item1,
					});
				}
				EnqueueBatch(batch, sourceName, out queued, out dropped);
			}
			if (queued > 0 || dropped > 0)
				Log.Info("FeedlineNews: 收到 {0} 条新标题（来源 {1}），入队 {2} 条，丢弃 {3} 条",
					received, string.IsNullOrWhiteSpace(sourceName) ? "未知" : sourceName, queued, dropped);
			return "{\"ok\":true,\"queued\":" + queued.ToString(CultureInfo.InvariantCulture)
				+ ",\"dropped\":" + dropped.ToString(CultureInfo.InvariantCulture) + "}";
		}

		/// <summary>
		/// 把一批条目并入队列。队列整体（现有 + 新批）始终按 ts 从旧到新排列；
		/// 超过 MaxQueue 时丢弃**最旧的**、保留**最新的**（容量上限内始终是最新的一批），
		/// 保留的条目仍按从旧到新朗读。
		/// </summary>
		private void EnqueueBatch(List<Announcement> batch, string sourceName, out int queued, out int dropped)
		{
			queued = 0;
			dropped = 0;
			if (batch.Count == 0)
				return;
			lock (queueLock)
			{
				if (queueClosed)
				{
					dropped = batch.Count;
					return;
				}

				// 合并现有队列与新批，按 ts 升序稳定排序（同 ts 保持到达顺序）。
				// 用原始下标做次序键：(ts, 到达顺序, 条目)
				var indexed = new List<Tuple<long, int, Announcement>>(queue.Count + batch.Count);
				var order = 0;
				foreach (var a in queue)
					indexed.Add(Tuple.Create(a.Ts, order++, a));
				foreach (var b in batch)
					indexed.Add(Tuple.Create(b.Ts, order++, b));
				indexed.Sort((a, b) =>
				{
					var c = a.Item1.CompareTo(b.Item1);
					return c != 0 ? c : a.Item2.CompareTo(b.Item2);
				});

				var overflow = Math.Max(0, indexed.Count - queueCapacity);
				var batchSet = new HashSet<Announcement>(batch);
				// 丢弃最旧的（排序后的前 overflow 条）
				for (var i = 0; i < overflow; i++)
				{
					var old = indexed[i].Item3;
					if (batchSet.Contains(old))
						dropped++;
					Log.Warn("FeedlineNews: 队列已满（{0}），丢弃最旧的 [{1}] {2}",
						queueCapacity,
						string.IsNullOrEmpty(old.SourceName) ? sourceName : old.SourceName,
						Short(old.Title, 40));
				}
				queue.Clear();
				for (var i = overflow; i < indexed.Count; i++)
				{
					var a = indexed[i].Item3;
					queue.AddLast(a);
					if (batchSet.Contains(a))
						queued++;
				}
				if (queue.Count > 0)
					Monitor.PulseAll(queueLock);
			}
		}

		private sealed class Announcement
		{
			public string Title = string.Empty;
			public string Lang = string.Empty;
			public string SourceName = string.Empty;
			public long Ts;
		}

		private string NormalizeTitle(string title)
		{
			if (string.IsNullOrWhiteSpace(title))
				return string.Empty;
			var sb = new StringBuilder(title.Length);
			var lastSpace = false;
			foreach (var raw in title)
			{
				var c = raw;
				if (char.IsWhiteSpace(c) || char.IsControl(c))
				{
					if (!lastSpace)
						sb.Append(' ');
					lastSpace = true;
					continue;
				}
				lastSpace = false;
				sb.Append(c);
			}
			var s = sb.ToString().Trim();
			if (s.Length > settings.MaxTitleChars)
				s = s.Substring(0, settings.MaxTitleChars);
			return s;
		}

		// ── 播报队列（单消费者，严格按入队顺序） ───────────────────────────

		private void WorkerLoop()
		{
			var ct = cts!.Token;
			while (!ct.IsCancellationRequested)
			{
				lock (queueLock)
				{
					while (queue.Count == 0 && !queueClosed && !ct.IsCancellationRequested)
					{
						try { Monitor.Wait(queueLock, 250); }
						catch (ThreadInterruptedException) { break; }
					}
					if (ct.IsCancellationRequested || (queueClosed && queue.Count == 0))
						break;
				}
				try
				{
					ProcessSession(ct);
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "FeedlineNews: 播报会话异常");
				}
			}
		}

		/// <summary>
		/// 一次播报会话：片头提示音 → 13 秒后开始逐条朗读 → 内容够长则循环提示音
		/// → 最后一条朗读结束前交叉淡入片尾提示音。
		/// </summary>
		private void ProcessSession(CancellationToken ct)
		{
			if (!sink.Active)
			{
				DropQueue("bot 当前不发送语音");
				return;
			}
			// 频道内没有其他人时不播报：避免对空气合成、消耗 TTS 额度并压低正在播放的音乐。
			if (!HasOtherClientInOwnChannel())
			{
				DropQueue("频道内没有其他用户");
				return;
			}
			// 用户手动暂停音乐时不强播，避免覆盖用户的暂停意图；下一条继续尝试。
			if (playManager.IsPlaying && player.Paused)
			{
				DropQueue("音乐处于暂停状态");
				return;
			}

			// 每场播报现解码当前时段曲目组（Intro/Loop/Outro 一组），播完在 finally 里释放。
			var selected = SelectCueGroup(DateTime.UtcNow);
			var cueSet = selected == null ? null : LoadCueSet(selected.Value.SlotName, selected.Value.Group);

			var voice = selected == null || string.IsNullOrWhiteSpace(selected.Value.Voice)
				? settings.Voice
				: selected.Value.Voice;
			var volume = ReadSharedTtsVolume();
			var gain = AudioValues.HumanVolumeToFactor(volume);
			var musicOn = playManager.IsPlaying;
			var holder = new object();
			var cue = new CueSource(cueSet?.Intro, cueSet?.Loop, cueSet?.Outro, gain, settings.CueSpeechDuckFactor);
			var cueHeld = false;
			try
			{
				player.MergePipe.Add(cue);
				player.HoldTimePipeActive(holder, musicOn);
				player.HoldMusicDucked(holder, settings.DuckMusicFactor);
				cueHeld = true;

				Log.Info("FeedlineNews: 开始新闻播报（语音 {0}，音量 {1:0.#}，{2}）",
					voice, volume, musicOn ? "与音乐混音，音乐压低" : "当前无音乐");

				var introDelayDone = false;
				var naturalEnd = true;
				while (!ct.IsCancellationRequested)
				{
					Announcement? ann = null;
					lock (queueLock)
					{
						if (queue.First != null)
						{
							ann = queue.First.Value;
							queue.RemoveFirst();
						}
					}
					if (ann == null)
						break;

					if (!PlayAnnouncement(ann, voice, cue, ref introDelayDone, ct))
					{
						naturalEnd = false;
						break;
					}
				}

				if (ct.IsCancellationRequested)
					naturalEnd = false;

				if (naturalEnd)
				{
					// 朗读全部结束：若尚未触发交叉淡入（例如剩余量估算偏差），这里补上；
					// 提示音同时线性恢复到原音量再进入片尾。
					cue.StartOutroFade();
					cue.SetSpeechDucked(false);
					cue.MarkSpeakingDone();
					WaitCueCompletion(cue, ct);
					Log.Info("FeedlineNews: 新闻播报会话结束");
				}
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: 播报会话异常");
			}
			finally
			{
				try { cue.SetSpeechDucked(false); } catch { }
				try { player.MergePipe.Remove(cue); } catch { }
				try { cue.Dispose(); } catch { }
				cueSet = null; // 释放本场提示音 PCM，交由 GC 回收
				if (cueHeld)
				{
					try { player.ReleaseMusicDucked(holder); } catch { }
					try { player.ReleaseTimePipeActive(holder, playManager.IsPlaying); } catch { }
				}
			}
		}

		/// <summary>队列里是否已经没有待播报条目。</summary>
		private bool IsQueueEmpty()
		{
			lock (queueLock)
				return queue.First == null;
		}

		/// <summary>跳过并丢弃当前队列里的全部条目（保持原有的逐条日志）。</summary>
		private void DropQueue(string reason)
		{
			lock (queueLock)
			{
				while (queue.First != null)
				{
					var ann = queue.First.Value;
					queue.RemoveFirst();
					Log.Info("FeedlineNews: {0}，跳过 [{1}] {2}",
						reason, ann.SourceName, Short(ann.Title, 40));
				}
			}
		}

		/// <summary>
		/// 等待片头提示音播放到 CueIntroDelaySeconds；进度以提示音已消费的 PCM
		/// 字节数折算，确保朗读真正在 intro 开始播放 13 秒后才开始。
		/// 返回 false 表示会话应中止（取消 / 音乐被暂停 / bot 不再发送语音）。
		/// </summary>
		private bool WaitIntroDelay(CueSource cue, CancellationToken ct)
		{
			var delay = settings.CueIntroDelaySeconds;
			if (delay <= 0 || !cue.HasIntro)
				return true;
			var wallDeadline = DateTime.UtcNow.AddSeconds(delay + 60);
			while (!ct.IsCancellationRequested)
			{
				if (!cue.HasIntro || cue.IntroFinished || cue.IntroPlayedSeconds >= delay)
					return true;
				if (playManager.IsPlaying && player.Paused)
				{
					Log.Info("FeedlineNews: 音乐被暂停，中止播报会话");
					return false;
				}
				if (!sink.Active)
				{
					Log.Info("FeedlineNews: bot 当前不发送语音，中止播报会话");
					return false;
				}
				if (!IsMixed(cue))
				{
					Log.Info("FeedlineNews: 背景提示音被移出混音，中止播报会话");
					return false;
				}
				if (player.Paused && !playManager.IsPlaying)
					player.Paused = false;
				if (DateTime.UtcNow >= wallDeadline)
				{
					Log.Warn("FeedlineNews: 等待片头提示音超时，直接开始朗读");
					return true;
				}
				Thread.Sleep(50);
			}
			return false;
		}

		/// <summary>全部朗读结束后，等背景提示音播完（当前循环点接片尾）。</summary>
		private void WaitCueCompletion(CueSource cue, CancellationToken ct)
		{
			var deadline = DateTime.UtcNow.AddSeconds(120);
			while (!ct.IsCancellationRequested)
			{
				if (cue.Completion.Task.IsCompleted || cue.Completion.Task.Wait(250))
					return;
				if (DateTime.UtcNow >= deadline)
				{
					Log.Warn("FeedlineNews: 等待片尾提示音超时");
					return;
				}
				// 提示音被外部移出混音（例如独自过久 StopTransientSources）时直接结束。
				if (!sink.Active || (playManager.IsPlaying && player.Paused) || !IsMixed(cue))
					return;
			}
		}

		/// <summary>音源是否仍在混音管线里（被 StopTransientSources 移除后不再等待）。</summary>
		private bool IsMixed(IAudioPassiveProducer producer)
		{
			foreach (var p in player.MergePipe.GetLiveProducers())
			{
				if (ReferenceEquals(p, producer))
					return true;
			}
			return false;
		}

		/// <summary>
		/// 检查 bot 当前所在频道里是否有其他普通客户端（排除自己和 ServerQuery）。
		/// 客户端列表由 TSLib 的 Book 根据服务器事件维护；读取失败时保守视为“无其他人”，
		/// 宁可跳过本条也不在无人频道里空播。
		/// </summary>
		private bool HasOtherClientInOwnChannel()
		{
			try
			{
				var self = book.Self();
				if (self == null)
					return false;
				var ownChannel = self.Channel;
				TSLib.Full.Book.Client[] clients;
				try
				{
					clients = book.Clients.Values.ToArray();
				}
				catch (Exception ex)
				{
					Log.Debug(ex, "FeedlineNews: 读取频道客户端列表失败，按无其他用户处理");
					return false;
				}
				foreach (var c in clients)
				{
					if (c.Id == self.Id)
						continue;
					if (c.Channel != ownChannel)
						continue;
					if (c.ClientType == ClientType.Query)
						continue;
					return true;
				}
				return false;
			}
			catch (Exception ex)
			{
				Log.Debug(ex, "FeedlineNews: 检查频道其他用户失败，按无其他用户处理");
				return false;
			}
		}

		private bool PlayAnnouncement(Announcement ann, string voice, CueSource cue, ref bool introDelayDone, CancellationToken ct)
		{
			if (!sink.Active)
			{
				Log.Info("FeedlineNews: bot 当前不发送语音，中止会话 [{0}] {1}",
					ann.SourceName, Short(ann.Title, 40));
				return false;
			}
			// 用户手动暂停音乐时不强播，避免覆盖用户的暂停意图；下一条继续尝试。
			if (playManager.IsPlaying && player.Paused)
			{
				Log.Info("FeedlineNews: 音乐处于暂停状态，中止会话 [{0}] {1}",
					ann.SourceName, Short(ann.Title, 40));
				return false;
			}

			Process? ffmpeg = null;
			NewsSource? source = null;
			Stream? pcmOut = null;
			Task? synthTask = null;
			var synthCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			long synthPcmBytes = 0;
			try
			{
				var t0 = DateTime.UtcNow;
				var body = ann.Title.Length > TtsMaxChars ? ann.Title.Substring(0, TtsMaxChars) : ann.Title;

				// 流式合成：ffmpeg 从 stdin 读 24kHz/16bit/单声道 PCM，WebSocket 收到一帧就写一帧；
				// 先启动合成，让首包与片头提示音等待重叠，不再等整段合成完才开始播。
				ffmpeg = StartFfmpegStream();
				var pcmOutLocal = ffmpeg.StandardInput.BaseStream;
				pcmOut = pcmOutLocal;
				var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				synthTask = Task.Run(async () =>
				{
					try
					{
						await SynthesizeStreaming(body, voice, pcmOutLocal,
							() => started.TrySetResult(true),
							n => Interlocked.Add(ref synthPcmBytes, n),
							synthCts.Token).ConfigureAwait(false);
					}
					catch (OperationCanceledException) when (synthCts.IsCancellationRequested)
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

				try
				{
					started.Task.ConfigureAwait(false).GetAwaiter().GetResult();
				}
				catch (OperationCanceledException)
				{
					if (ct.IsCancellationRequested)
						return false;
					Log.Warn("FeedlineNews: TTS 合成超时，跳过 [{0}] {1}",
						ann.SourceName, Short(ann.Title, 40));
					return true;
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "FeedlineNews: TTS 合成失败，跳过 [{0}] {1}",
						ann.SourceName, Short(ann.Title, 40));
					return !ct.IsCancellationRequested;
				}
				if (ct.IsCancellationRequested)
					return false;

				// 第一条先发起合成，再等片头那 12 秒：合成耗时与提示音播放重叠。
				if (!introDelayDone)
				{
					if (!WaitIntroDelay(cue, ct))
						return false;
					introDelayDone = true;
				}

				var volume = ReadSharedTtsVolume();
				var gain = AudioValues.HumanVolumeToFactor(volume);
				var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				source = new NewsSource(ffmpeg.StandardOutput.BaseStream, gain,
					() => done.TrySetResult(true));

				player.MergePipe.Add(source);
				// 人声开始朗读时压低背景提示音（片头/循环/片尾），读完在 finally 里恢复。
				cue.SetSpeechDucked(true);

				Log.Info("FeedlineNews: 新闻播报 [{0}]「{1}」（语音 {2}，音量 {3:0.#}，流式）",
					ann.SourceName, Short(ann.Title, 60), voice, volume);

				var maxSeconds = Math.Max(60.0, body.Length / 2.5) + 60.0;
				var deadline = DateTime.UtcNow.AddSeconds(maxSeconds);
				var lastProgressAt = DateTime.UtcNow;
				var lastPcm = -1L;
				var lastConsumed = -1L;
				var aborted = false;
				var outroFadeStarted = false;
				while (!done.Task.IsCompleted && !ct.IsCancellationRequested)
				{
					if (done.Task.Wait(50))
						break;

					var pcmNow = Interlocked.Read(ref synthPcmBytes);
					var consumedNow = source.Consumed;
					if (pcmNow != lastPcm || consumedNow != lastConsumed)
					{
						lastPcm = pcmNow;
						lastConsumed = consumedNow;
						lastProgressAt = DateTime.UtcNow;
					}

					if (DateTime.UtcNow >= deadline
						|| (DateTime.UtcNow - lastProgressAt > TimeSpan.FromSeconds(60) && !synthTask.IsCompleted))
					{
						Log.Warn("FeedlineNews: 播报超时 [{0}] {1}", ann.SourceName, Short(ann.Title, 40));
						aborted = true;
						break;
					}
					if (player.Paused && !playManager.IsPlaying)
						player.Paused = false;
					else if (player.Paused && playManager.IsPlaying)
					{
						Log.Info("FeedlineNews: 音乐被暂停，中止会话 [{0}] {1}",
							ann.SourceName, Short(ann.Title, 40));
						aborted = true;
						break;
					}
					else if (!IsMixed(source))
					{
						Log.Info("FeedlineNews: 音源被移出混音，中止会话 [{0}] {1}",
							ann.SourceName, Short(ann.Title, 40));
						aborted = true;
						break;
					}
					else if (!outroFadeStarted && IsQueueEmpty() && source.Eof)
					{
						// 最后一条即将结束时：不等循环点，直接开始交叉淡入片尾。
						var totalBytes = source.Produced;
						var remaining = (totalBytes - source.Consumed) / (double)PcmBytesPerSecond;
						if (remaining <= OutroFadeLeadSeconds)
						{
							Log.Info("FeedlineNews: 最后一条即将结束（剩余 {0:0.0}s），开始交叉淡入片尾提示音", Math.Max(0, remaining));
							cue.StartOutroFade();
							outroFadeStarted = true;
						}
					}
				}

				if (done.Task.IsCompleted)
				{
					Log.Info("FeedlineNews: 播报完成「{0}」（{1:0.0}s，流式 PCM {2} 字节，消费 {3}/{4} 字节）",
						Short(ann.Title, 60), (DateTime.UtcNow - t0).TotalSeconds,
						Interlocked.Read(ref synthPcmBytes), source.Consumed, source.Produced);
				}
				if (synthTask.IsFaulted)
				{
					var ex = synthTask.Exception?.GetBaseException();
					Log.Warn(ex, "FeedlineNews: 流式 TTS 合成中断 [{0}] {1}",
						ann.SourceName, Short(ann.Title, 40));
				}
				if (aborted || ct.IsCancellationRequested)
					return false;
				return true;
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: 播报异常 [{0}] {1}", ann.SourceName, Short(ann.Title, 40));
				return !ct.IsCancellationRequested;
			}
			finally
			{
				try { synthCts.Cancel(); } catch { }
				if (pcmOut != null)
				{
					try { pcmOut.Dispose(); } catch { }
				}
				if (source != null)
				{
					try { player.MergePipe.Remove(source); } catch { }
					try { source.Dispose(); } catch { }
				}
				if (ffmpeg != null)
				{
					try { if (!ffmpeg.HasExited) ffmpeg.Kill(); } catch { }
					try { ffmpeg.Dispose(); } catch { }
				}
				if (synthTask != null)
				{
					try { synthTask.ConfigureAwait(false).GetAwaiter().GetResult(); } catch { }
				}
				synthCts.Dispose();
			}
		}

		// ── 语音选择与流式合成（百炼 TTS） ─────────────────────────────────

		/// <summary>
		/// 音色名解析，与 ChatBridge 一致：loongstella（女声，默认）/ longanzhi（龙安智男声），
		/// 也接受 female/male/女/男 以及旧别名 stella/tide；未知音色降级为默认音色。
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
				return TtsDefaultVoice;
			}
		}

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
					return Short(text, 200);
			}
			catch { }
			return Short(json, 200);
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
				Log.Warn(ex, "FeedlineNews: 读取百炼配置失败（{0}）", BailianConfigFile);
				return null;
			}
		}

		// ── ffmpeg 转码（与 ChatBridge TtsSpeaker 同一管道） ────────────────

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
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel");
			psi.ArgumentList.Add("error");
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
					Log.Debug("FeedlineNews ffmpeg: {0}", e.Data);
			};
			if (!proc.Start())
				throw new InvalidOperationException("无法启动 ffmpeg。");
			proc.BeginErrorReadLine();
			return proc;
		}

		// ── 与现有 TTS 轨共用同一份音量（ChatBridge.settings.json 的 TtsVolume） ──

		private float ReadSharedTtsVolume()
		{
			lock (volumeLock)
			{
				try
				{
					if (File.Exists(chatBridgeSettingsFile))
					{
						var root = JObject.Parse(File.ReadAllText(chatBridgeSettingsFile));
						var tok = root["TtsVolume"];
						if (tok != null
							&& float.TryParse(tok.ToString(), NumberStyles.Float,
								CultureInfo.InvariantCulture, out var v))
						{
							if (v < 0) v = 0;
							if (v > 100) v = 100;
							cachedTtsVolume = v;
						}
					}
				}
				catch (Exception ex)
				{
					Log.Debug(ex, "FeedlineNews: 读取共享播报音量失败，沿用 {0:0.#}", cachedTtsVolume);
				}
				return cachedTtsVolume;
			}
		}

		private static string Short(string text, int max)
		{
			if (text == null)
				return string.Empty;
			return text.Length <= max ? text : text.Substring(0, Math.Max(0, max - 1)) + "…";
		}

		/// <summary>对 16bit PCM 逐采样乘 gain（CueSource 与 NewsSource 共用）。</summary>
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

		// ── 片头 / 循环 / 片尾提示音（按场现解码 + 状态机音源） ─────────────

		/// <summary>
		/// 按北京时间选出生效时段，并在该时段的曲组数组里按顺序循环取下一组
		/// （Intro/Loop/Outro 一组）；无法确定时退回第一个时段。
		/// </summary>
		private (string SlotName, CueSetSettings Group, string Voice)? SelectCueGroup(DateTime utcNow)
		{
			lock (settingsLock)
			{
				var slots = settings.TimeSlots;
				if (slots.Count == 0)
					return null;
				var beijing = DateTime.SpecifyKind(utcNow + BeijingOffset, DateTimeKind.Unspecified);
				var nowTs = beijing.TimeOfDay;
				TimeSlotSettings? chosen = null;
				foreach (var s in slots)
				{
					if (string.IsNullOrWhiteSpace(s.StartTime) || string.IsNullOrWhiteSpace(s.EndTime))
						continue;
					if (!TryParseClock(s.StartTime, out var start) || !TryParseClock(s.EndTime, out var end))
						continue;
					if (InWindow(nowTs, start, end))
					{
						chosen = s;
						break;
					}
				}
				// 没有命中任何时间窗：优先使用第一个无时间窗（全天）的时段，否则第一个时段。
				if (chosen == null)
				{
					foreach (var s in slots)
					{
						if (string.IsNullOrWhiteSpace(s.StartTime) && string.IsNullOrWhiteSpace(s.EndTime))
						{
							chosen = s;
							break;
						}
					}
				}
				chosen ??= slots[0];
				if (chosen.CueSets == null || chosen.CueSets.Count == 0)
					return null;
				var sets = chosen.CueSets;
				if (!cueCursor.TryGetValue(chosen, out var index) || index < 0 || index >= sets.Count)
					index = 0;
				var current = sets[index];
				if (current == null)
				{
					index = 0;
					current = sets[0];
					if (current == null)
						return null;
				}
				// 拷一份快照给播报线程，避免命令并发修改曲组列表时读到半更新的对象。
				var group = new CueSetSettings
				{
					Name = current.Name ?? string.Empty,
					Intro = current.Intro ?? string.Empty,
					Loop = current.Loop ?? string.Empty,
					Outro = current.Outro ?? string.Empty,
				};
				cueCursor[chosen] = (index + 1) % sets.Count;
				var slotName = SlotNameOf(chosen);
				Log.Info("FeedlineNews: 时段「{0}」按顺序循环到第 {1}/{2} 组曲目「{3}」",
					slotName, index + 1, sets.Count,
					string.IsNullOrWhiteSpace(group.Name) ? (index + 1).ToString(CultureInfo.InvariantCulture) : group.Name);
				return (slotName, group, chosen.Voice ?? string.Empty);
			}
		}

		private static string SlotNameOf(TimeSlotSettings slot)
		{
			if (!string.IsNullOrWhiteSpace(slot.Name))
				return slot.Name.Trim();
			return "default";
		}

		/// <summary>把当前曲目组的 Intro/Loop/Outro 现解码成 PCM；本场播报结束后丢弃。</summary>
		private CueSet LoadCueSet(string slotName, CueSetSettings group)
		{
			var name = string.IsNullOrWhiteSpace(group.Name) ? "0" : group.Name;
			var label = slotName + "/" + name + " ";
			var set = new CueSet
			{
				Intro = DecodeCue(group.Intro, label + "片头"),
				Loop = DecodeCue(group.Loop, label + "循环"),
				Outro = DecodeCue(group.Outro, label + "片尾"),
			};
			Log.Info("FeedlineNews: 时段「{0}」曲目组「{1}」已加载（片头 {2}，循环 {3}，片尾 {4}）",
				slotName,
				name,
				set.Intro != null ? "已加载" : "缺失",
				set.Loop != null ? "已加载" : "缺失",
				set.Outro != null ? "已加载" : "缺失");
			return set;
		}

		// ── 运行时配乐曲组管理（!newscue，持久化到 FeedlineNews.settings.json） ──

		[Command("newscue")]
		[Usage("", "显示各时段配乐曲组与下一场将使用的曲目组。")]
		[Usage("list [slot]", "列出指定时段（或全部时段）的配乐曲组。")]
		[Usage("add <slot> <name> <intro> <loop> <outro>", "向时段追加一组配乐（三段落路径须为存在的文件），立即持久化。")]
		[Usage("remove <slot> <name|序号>", "从时段删除一组配乐（至少保留一组），立即持久化。")]
		[Usage("voice <slot> <loongstella|longanzhi|inherit>", "设置该时段的朗读音色（inherit 继承全局 Voice），立即持久化。")]
		public string CommandNewscue(params string[] args)
		{
			var a = args ?? Array.Empty<string>();
			var head = a.Length == 0 ? "list" : a[0].Trim().ToLowerInvariant();
			switch (head)
			{
			case "list":
			case "show":
				return DescribeCueSlots(a.Length >= 2 ? a[1].Trim() : null);

			case "add":
				if (a.Length < 6)
					throw new CommandException("用法：!newscue add <slot> <name> <intro> <loop> <outro>", CommandExceptionReason.CommandError);
				return AddCueGroup(a[1].Trim(), a[2].Trim(), a[3].Trim(), a[4].Trim(), a[5].Trim());

			case "remove":
			case "rm":
				if (a.Length < 3)
					throw new CommandException("用法：!newscue remove <slot> <name|序号>", CommandExceptionReason.CommandError);
				return RemoveCueGroup(a[1].Trim(), a[2].Trim());

			case "voice":
				if (a.Length < 3)
					throw new CommandException("用法：!newscue voice <slot> <loongstella|longanzhi|inherit>", CommandExceptionReason.CommandError);
				return SetSlotVoice(a[1].Trim(), a[2].Trim());

			case "help":
			case "?":
				return "用法：!newscue [list [slot] | add <slot> <name> <intro> <loop> <outro> | remove <slot> <name|序号> | voice <slot> <loongstella|longanzhi|inherit>]";

			default:
				throw new CommandException(
					"用法：!newscue [list [slot] | add <slot> <name> <intro> <loop> <outro> | remove <slot> <name|序号> | voice <slot> <loongstella|longanzhi|inherit>]",
					CommandExceptionReason.CommandError);
			}
		}

		private string SetSlotVoice(string slotName, string voiceArg)
		{
			string stored;
			string display;
			if (voiceArg.Equals("inherit", StringComparison.OrdinalIgnoreCase))
			{
				stored = string.Empty;
				display = "继承全局音色";
			}
			else
			{
				stored = NormalizeVoice(voiceArg, out var fellBack);
				if (fellBack)
					throw new CommandException("未知音色：「" + voiceArg + "」（可用 loongstella / longanzhi / inherit）", CommandExceptionReason.CommandError);
				display = stored;
			}
			string message;
			lock (settingsLock)
			{
				var slot = FindSlotLocked(slotName);
				if (slot == null)
					throw new CommandException("没有这个时段：「" + slotName + "」", CommandExceptionReason.CommandError);
				slot.Voice = stored;
				message = "时段「" + SlotNameOf(slot) + "」的朗读音色已设为 " + display + "。";
			}
			return SaveSettings() ? message : message + "但写入设置文件失败，重启后会丢失。";
		}

		private string DescribeCueSlots(string? slotFilter)
		{
			lock (settingsLock)
			{
				var slots = settings.TimeSlots;
				if (slots.Count == 0)
					return "FeedlineNews：没有配置任何时段。";
				TimeSlotSettings? only = null;
				if (!string.IsNullOrWhiteSpace(slotFilter))
				{
					only = FindSlotLocked(slotFilter);
					if (only == null)
						throw new CommandException("没有这个时段：「" + slotFilter + "」", CommandExceptionReason.CommandError);
				}
				var sb = new StringBuilder();
				foreach (var slot in slots)
				{
					if (only != null && !ReferenceEquals(slot, only))
						continue;
					var slotName = SlotNameOf(slot);
					if (sb.Length > 0)
						sb.Append('\n');
					var window = string.IsNullOrWhiteSpace(slot.StartTime) && string.IsNullOrWhiteSpace(slot.EndTime)
						? "全天"
						: slot.StartTime + "–" + slot.EndTime;
					var slotVoice = string.IsNullOrWhiteSpace(slot.Voice) ? "继承" : slot.Voice;
					sb.Append("时段 ").Append(slotName).Append("（").Append(window).Append("，")
						.Append(slotVoice).Append("，").Append(slot.CueSets?.Count ?? 0).Append(" 组）：");
					if (slot.CueSets == null || slot.CueSets.Count == 0)
					{
						sb.Append("（空）");
						continue;
					}
					cueCursor.TryGetValue(slot, out var next);
					for (var i = 0; i < slot.CueSets.Count; i++)
					{
						var c = slot.CueSets[i];
						sb.Append('\n').Append("  ").Append(i + 1).Append(". ")
							.Append(string.IsNullOrWhiteSpace(c.Name) ? (i + 1).ToString(CultureInfo.InvariantCulture) : c.Name);
						if (i == next)
							sb.Append("（下一场）");
					}
				}
				return sb.ToString();
			}
		}

		private string AddCueGroup(string slotName, string groupName, string intro, string loop, string outro)
		{
			if (string.IsNullOrWhiteSpace(groupName))
				throw new CommandException("曲组名不能为空。", CommandExceptionReason.CommandError);
			foreach (var pair in new[] { Tuple.Create("片头", intro), Tuple.Create("循环", loop), Tuple.Create("片尾", outro) })
			{
				if (string.IsNullOrWhiteSpace(pair.Item2) || !File.Exists(pair.Item2))
					throw new CommandException(pair.Item1 + "文件不存在：" + pair.Item2, CommandExceptionReason.CommandError);
			}

			string message;
			lock (settingsLock)
			{
				var slot = FindSlotLocked(slotName);
				if (slot == null)
					throw new CommandException("没有这个时段：「" + slotName + "」", CommandExceptionReason.CommandError);
				slot.CueSets ??= new List<CueSetSettings>();
				if (slot.CueSets.Any(c => c != null && c.Name.Equals(groupName, StringComparison.OrdinalIgnoreCase)))
					throw new CommandException("时段「" + slotName + "」已有同名曲组「" + groupName + "」，请先 remove 再添加。", CommandExceptionReason.CommandError);
				slot.CueSets.Add(new CueSetSettings
				{
					Name = groupName,
					Intro = intro,
					Loop = loop,
					Outro = outro,
				});
				message = "已向时段「" + SlotNameOf(slot) + "」添加曲组「" + groupName + "」（共 "
					+ slot.CueSets.Count.ToString(CultureInfo.InvariantCulture) + " 组）。";
			}
			return SaveSettings() ? message : message + "但写入设置文件失败，重启后会丢失。";
		}

		private string RemoveCueGroup(string slotName, string target)
		{
			string message;
			lock (settingsLock)
			{
				var slot = FindSlotLocked(slotName);
				if (slot == null)
					throw new CommandException("没有这个时段：「" + slotName + "」", CommandExceptionReason.CommandError);
				var sets = slot.CueSets;
				if (sets == null || sets.Count == 0)
					throw new CommandException("时段「" + slotName + "」没有曲组可删除。", CommandExceptionReason.CommandError);

				var index = -1;
				if (int.TryParse(target, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
				{
					if (parsed >= 1 && parsed <= sets.Count)
						index = parsed - 1;
				}
				if (index < 0)
				{
					for (var i = 0; i < sets.Count; i++)
					{
						if (sets[i] != null && sets[i].Name.Equals(target, StringComparison.OrdinalIgnoreCase))
						{
							index = i;
							break;
						}
					}
				}
				if (index < 0)
					throw new CommandException("时段「" + slotName + "」里没有曲组「" + target + "」。", CommandExceptionReason.CommandError);
				if (sets.Count <= 1)
					throw new CommandException("时段「" + slotName + "」至少保留一组曲目，不能删除最后一组。", CommandExceptionReason.CommandError);

				var removed = sets[index];
				sets.RemoveAt(index);
				if (cueCursor.TryGetValue(slot, out var cur))
				{
					if (index < cur) cur--;
					if (cur < 0 || cur >= sets.Count) cur = 0;
					cueCursor[slot] = cur;
				}
				message = "已从时段「" + SlotNameOf(slot) + "」删除曲组「"
					+ (string.IsNullOrWhiteSpace(removed.Name) ? target : removed.Name) + "」（剩余 "
					+ sets.Count.ToString(CultureInfo.InvariantCulture) + " 组）。";
			}
			return SaveSettings() ? message : message + "但写入设置文件失败，重启后会丢失。";
		}

		private TimeSlotSettings? FindSlotLocked(string slotName)
		{
			if (string.IsNullOrWhiteSpace(slotName))
				return null;
			foreach (var s in settings.TimeSlots)
			{
				if (s == null)
					continue;
				if (s.Name != null && s.Name.Equals(slotName, StringComparison.OrdinalIgnoreCase))
					return s;
			}
			return null;
		}

		/// <summary>把当前设置原子写回 FeedlineNews.settings.json。</summary>
		private bool SaveSettings()
		{
			try
			{
				lock (saveLock)
				{
					string json;
					lock (settingsLock)
					{
						json = JsonConvert.SerializeObject(settings, Formatting.Indented);
					}
					var dir = Path.GetDirectoryName(settingsFile);
					if (!string.IsNullOrEmpty(dir))
						Directory.CreateDirectory(dir);
					var tmp = settingsFile + ".tmp";
					File.WriteAllText(tmp, json, new UTF8Encoding(false));
					if (File.Exists(settingsFile))
						File.Replace(tmp, settingsFile, null);
					else
						File.Move(tmp, settingsFile);
				}
				Log.Info("FeedlineNews: 已保存设置 {0}", settingsFile);
				return true;
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: 写不了设置 {0}", settingsFile);
				return false;
			}
		}

		private static bool TryParseClock(string text, out TimeSpan time)
		{
			time = default;
			var parts = text.Split(':');
			if (parts.Length != 2)
				return false;
			if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
				return false;
			if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m))
				return false;
			if (h < 0 || h > 23 || m < 0 || m > 59)
				return false;
			time = new TimeSpan(h, m, 0);
			return true;
		}

		private static bool InWindow(TimeSpan now, TimeSpan start, TimeSpan end)
		{
			if (start <= end)
				return now >= start && now < end;
			// 跨午夜：end（如 06:00）之后到 start（如 21:00）之前属于白天。
			return now >= start || now < end;
		}

		/// <summary>把 mp3/wav 提示音用 ffmpeg 解码成 48kHz/16bit/立体声 PCM；失败记 WARN 返回 null。</summary>
		private byte[]? DecodeCue(string path, string label)
		{
			try
			{
				if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
				{
					Log.Warn("FeedlineNews: {0}提示音不存在：{1}", label, path);
					return null;
				}
				var psi = new ProcessStartInfo
				{
					FileName = ffmpegPath,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true,
				};
				psi.ArgumentList.Add("-hide_banner");
				psi.ArgumentList.Add("-loglevel");
				psi.ArgumentList.Add("error");
				psi.ArgumentList.Add("-i");
				psi.ArgumentList.Add(path);
				foreach (var arg in new[] { "-ac", "2", "-ar", "48000", "-f", "s16le", "-acodec", "pcm_s16le", "pipe:1" })
					psi.ArgumentList.Add(arg);
				using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
				proc.ErrorDataReceived += (s, e) =>
				{
					if (!string.IsNullOrEmpty(e.Data))
						Log.Debug("FeedlineNews cue ffmpeg: {0}", e.Data);
				};
				if (!proc.Start())
					throw new InvalidOperationException("无法启动 ffmpeg。");
				proc.BeginErrorReadLine();
				using var ms = new MemoryStream();
				var buf = new byte[ReadChunk];
				int read;
				while ((read = proc.StandardOutput.BaseStream.Read(buf, 0, buf.Length)) > 0)
					ms.Write(buf, 0, read);
				try { proc.WaitForExit(5000); } catch { }
				var pcm = ms.ToArray();
				var frames = pcm.Length / PcmFrameBytes;
				if (frames <= 0)
				{
					Log.Warn("FeedlineNews: {0}提示音解码为空：{1}", label, path);
					return null;
				}
				if (frames * PcmFrameBytes != pcm.Length)
					Array.Resize(ref pcm, frames * PcmFrameBytes);
				Log.Info("FeedlineNews: 已载入{0}提示音 {1}（{2:0.#}s）",
					label, path, pcm.Length / (double)PcmBytesPerSecond);
				return pcm;
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: 载入{0}提示音失败：{1}", label, path);
				return null;
			}
		}

		/// <summary>
		/// 背景提示音音源：片头 →（内容够长）循环 → 下一个循环点接片尾。
		/// 朗读结束后调用 MarkSpeakingDone()；若当时仍在片头/循环中，
		/// 会在片头结束（无循环）或下一个循环点切入片尾。
		/// 与 NewsSource 一样是非阻塞 IAudioPassiveProducer，可并入手 MergePipe。
		/// </summary>
		private sealed class CueSource : IAudioPassiveProducer, IDisposable
		{
			private enum Stage { Intro, Loop, Outro, Crossfade, Waiting, Done }

			private byte[]? intro;
			private byte[]? loop;
			private byte[]? outro;
			private readonly float gain;
			private readonly float speechDuckFactor;
			// 提示音音量线性渐变采样数：500ms @ 48kHz 立体声（每 short 一个样本）。
			private const long SpeechUnduckFadeSamples = 48000L;
			private float speechGain = 1f;
			private float speechTarget = 1f;
			private long speechRampRemaining;
			private float speechRampStep;
			private readonly object sync = new object();
			private readonly TaskCompletionSource<bool> completion =
				new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			private Stage stage;
			private int pos;
			private long consumed;
			private long introConsumed;
			private int speakingDone;
			private bool outroFadeRequested;
			private byte[]? fadeFromPcm;
			private bool fadeFromLoop;
			private int fadeFromPos;
			private byte[]? fadeToPcm;
			private bool fadeToLoop;
			private int fadeToPos;
			private long xfadeRemaining;
			private long xfadeTotal;
			private Stage crossfadeNextStage;
			private volatile bool disposed;

			public CueSource(byte[]? intro, byte[]? loop, byte[]? outro, float gain, float speechDuckFactor)
			{
				this.intro = intro != null && intro.Length >= PcmFrameBytes ? intro : null;
				this.loop = loop != null && loop.Length >= PcmFrameBytes ? loop : null;
				this.outro = outro != null && outro.Length >= PcmFrameBytes ? outro : null;
				this.gain = gain;
				this.speechDuckFactor = speechDuckFactor > 0f && speechDuckFactor <= 1f ? speechDuckFactor : 1f;
				stage = this.intro != null ? Stage.Intro
					: this.loop != null ? Stage.Loop
					: this.outro != null ? Stage.Outro
					: Stage.Done;
				if (stage == Stage.Done)
					completion.TrySetResult(true);
			}

			public bool HasIntro => intro != null;

			/// <summary>片头已经播放的秒数（按已消费的 PCM 字节换算）。</summary>
			public double IntroPlayedSeconds => Interlocked.Read(ref introConsumed) / (double)PcmBytesPerSecond;

			/// <summary>片头是否已播完（或根本没有片头）。</summary>
			public bool IntroFinished
			{
				get { lock (sync) return intro == null || (stage != Stage.Intro && !(stage == Stage.Crossfade && !fadeFromLoop)); }
			}

			public TaskCompletionSource<bool> Completion => completion;

			public void MarkSpeakingDone() => Interlocked.Exchange(ref speakingDone, 1);

			/// <summary>最后一条人声即将结束时调用：不等循环点，直接交叉淡入到片尾。</summary>
			public void StartOutroFade()
			{
				lock (sync)
				{
					if (outro == null || stage == Stage.Outro || stage == Stage.Done)
						return;
					if (stage == Stage.Crossfade)
					{
						// 正在淡入到别的段（如 loop）：记下请求，等到达该段后再淡入片尾。
						if (crossfadeNextStage != Stage.Outro)
							outroFadeRequested = true;
						return;
					}
					outroFadeRequested = true;
				}
			}

			/// <summary>
			/// 从当前段（intro/loop）交叉淡入到目标段（loop/outro）。
			/// 只在段切换时调用；loop 自身的循环点不经过这里。
			/// </summary>
			private void BeginCrossfade(Stage toStage, byte[] toPcm, bool toLoop)
			{
				fadeFromPcm = stage == Stage.Intro ? intro : loop;
				fadeFromLoop = stage == Stage.Loop;
				fadeFromPos = pos;
				fadeToPcm = toPcm;
				fadeToLoop = toLoop;
				fadeToPos = 0;

				// 淡出源不循环（intro）时，把过渡限制在源剩余音频内：
				// 否则源先耗尽、淡入还没走完，会听到音量凹陷。若已到段尾则直接进目标段。
				var total = SpeechUnduckFadeSamples;
				if (fadeFromPcm != null && !fadeFromLoop)
				{
					var remShorts = Math.Max(0, (fadeFromPcm.Length - fadeFromPos) / 2);
					if (remShorts < total)
						total = remShorts;
				}
				if (total <= 0)
				{
					fadeFromPcm = null;
					fadeToPcm = null;
					pos = 0;
					crossfadeNextStage = toStage;
					stage = toStage;
					if (stage == Stage.Done)
						Complete();
					return;
				}

				xfadeRemaining = total;
				xfadeTotal = total;
				crossfadeNextStage = toStage;
				stage = Stage.Crossfade;
				if (toStage == Stage.Outro)
				{
					// 进入片尾意味着朗读结束：与交叉淡入同步把提示音从压低音量线性恢复到原音量。
					if (Math.Abs(speechGain - 1f) >= 1e-4f && (speechRampRemaining <= 0 || speechTarget < 1f))
					{
						speechTarget = 1f;
						speechRampRemaining = SpeechUnduckFadeSamples;
						speechRampStep = (1f - speechGain) / SpeechUnduckFadeSamples;
					}
				}
			}

			/// <summary>人声朗读期间压低提示音；开始与结束都做 500ms 线性渐变。</summary>
			public void SetSpeechDucked(bool ducked)
			{
				lock (sync)
				{
					var target = ducked ? speechDuckFactor : 1f;
					if (ducked)
					{
						// 已经在压低途中（或已压到位）就不重启渐变，避免反复调用把淡出拉长。
						if (speechRampRemaining > 0 && speechTarget <= speechDuckFactor)
							return;
						if (speechRampRemaining <= 0 && Math.Abs(speechGain - target) < 1e-4f)
							return;
					}
					else
					{
						if (Math.Abs(speechGain - 1f) < 1e-4f)
						{
							speechGain = 1f;
							speechTarget = 1f;
							speechRampRemaining = 0;
							speechRampStep = 0f;
							return;
						}
						// 已经在恢复途中就不重启渐变，避免反复调用把淡入拉长。
						if (speechRampRemaining > 0 && speechTarget >= 1f)
							return;
					}
					// 从当前增益出发线性过渡到目标，覆盖进行中的反向渐变。
					speechTarget = target;
					speechRampRemaining = SpeechUnduckFadeSamples;
					speechRampStep = (target - speechGain) / SpeechUnduckFadeSamples;
				}
			}

			/// <summary>按当前 speechGain（可能处于线性恢复中）缩放并混入输出。</summary>
			private void ApplyCueGain(byte[] src, int srcOffset, byte[] dst, int dstOffset, int count)
			{
				if (speechRampRemaining <= 0)
				{
					ApplyGain(src, srcOffset, dst, dstOffset, count, gain * speechGain);
					return;
				}
				var samples = count / 2;
				for (var i = 0; i < samples; i++)
				{
					var sample = (short)(src[srcOffset + i * 2] | (src[srcOffset + i * 2 + 1] << 8));
					var value = (int)(sample * (gain * speechGain));
					if (value > short.MaxValue) value = short.MaxValue;
					else if (value < short.MinValue) value = short.MinValue;
					dst[dstOffset + i * 2] = (byte)value;
					dst[dstOffset + i * 2 + 1] = (byte)(value >> 8);
					if (speechRampRemaining > 0)
					{
						speechGain += speechRampStep;
						speechRampRemaining--;
						if (speechRampRemaining == 0)
						{
							speechGain = speechTarget;
							speechRampStep = 0f;
						}
					}
				}
			}

			private static short ReadShort(byte[] src, int offset)
				=> (short)(src[offset] | (src[offset + 1] << 8));

			private static void WriteShort(byte[] dst, int offset, short value)
			{
				dst[offset] = (byte)value;
				dst[offset + 1] = (byte)(value >> 8);
			}

			public int Read(byte[] buffer, int offset, int length, out Meta? meta)
			{
				meta = null;
				if (disposed || length < PcmFrameBytes)
					return 0;
				lock (sync)
				{
					if (disposed)
						return 0;
					if (outroFadeRequested)
					{
						if (stage == Stage.Intro || stage == Stage.Loop)
						{
							outroFadeRequested = false;
							if (outro != null)
								BeginCrossfade(Stage.Outro, outro, false);
						}
						else if (stage == Stage.Waiting)
						{
							outroFadeRequested = false;
							pos = 0;
							stage = outro != null ? Stage.Outro : Stage.Done;
							if (stage == Stage.Done)
								Complete();
						}
						else if (stage != Stage.Crossfade)
						{
							// Outro/Done：请求已无意义。
							outroFadeRequested = false;
						}
						// 正在过渡（如 intro→loop）：保留请求，到达下一段后立即处理。
					}
					// intro 即将播完（剩余不超过一个过渡时长）时，提前与下一段交叉淡入，
					// 让 intro 的尾音与 loop/outro 的开头真正重叠，而不是在结尾硬切。
					if (stage == Stage.Intro && intro != null)
					{
						var remBytes = intro.Length - pos;
						if (remBytes >= 0 && remBytes <= SpeechUnduckFadeSamples * 2)
						{
							if (speakingDone != 0)
							{
								if (outro != null)
									BeginCrossfade(Stage.Outro, outro, false);
							}
							else if (loop != null)
							{
								BeginCrossfade(Stage.Loop, loop, true);
							}
						}
					}
					// loop 即将到达循环点且朗读已结束时，提前交叉淡入到片尾；
					// loop 自身继续循环（未读完）则保持无缝，不加过渡。
					if (stage == Stage.Loop && loop != null && speakingDone != 0 && outro != null)
					{
						var remBytes = loop.Length - pos;
						if (remBytes >= 0 && remBytes <= SpeechUnduckFadeSamples * 2)
							BeginCrossfade(Stage.Outro, outro, false);
					}
					while (true)
					{
						switch (stage)
						{
						case Stage.Intro:
						{
							var pcm = intro!;
							var take = AlignTake(pcm.Length - pos, length);
							if (take <= 0)
							{
								pos = 0;
								if (speakingDone != 0)
									stage = outro != null ? Stage.Outro : Stage.Done;
								else if (loop != null)
									stage = Stage.Loop;
								else
									stage = Stage.Waiting;
								if (stage == Stage.Done)
									Complete();
								continue;
							}
							ApplyCueGain(pcm, pos, buffer, offset, take);
							pos += take;
							consumed += take;
							Interlocked.Add(ref introConsumed, take);
							return take;
						}
						case Stage.Loop:
						{
							var pcm = loop!;
							var take = AlignTake(pcm.Length - pos, length);
							if (take <= 0)
							{
								// 到达循环点：已读完则交叉淡入接片尾，否则从头开始下一轮循环（无缝）。
								if (speakingDone != 0)
								{
									if (outro != null)
									{
										BeginCrossfade(Stage.Outro, outro, false);
										continue;
									}
									pos = 0;
									stage = Stage.Done;
									Complete();
								}
								else
								{
									pos = 0;
								}
								continue;
							}
							ApplyCueGain(pcm, pos, buffer, offset, take);
							pos += take;
							consumed += take;
							return take;
						}
						case Stage.Outro:
						{
							var pcm = outro!;
							var take = AlignTake(pcm.Length - pos, length);
							if (take <= 0)
							{
								stage = Stage.Done;
								Complete();
								return 0;
							}
							ApplyCueGain(pcm, pos, buffer, offset, take);
							pos += take;
							consumed += take;
							return take;
						}
						case Stage.Crossfade:
						{
							var fromPcm = fadeFromPcm;
							var toPcm = fadeToPcm;
							if (toPcm == null || xfadeRemaining <= 0)
							{
								var next = toPcm != null ? crossfadeNextStage : Stage.Done;
								fadeFromPcm = null;
								fadeToPcm = null;
								pos = fadeToPos;
								fadeToPos = 0;
								stage = next;
								if (stage == Stage.Done)
									Complete();
								continue;
							}
							var maxShorts = length / 2;
							var n = (int)Math.Min(maxShorts, xfadeRemaining);
							n -= n % 2;
							if (n <= 0)
							{
								fadeFromPcm = null;
								fadeToPcm = null;
								pos = fadeToPos;
								fadeToPos = 0;
								stage = crossfadeNextStage;
								continue;
							}
							var framesTotal = Math.Max(1L, xfadeTotal / 2);
							var framesDone = (xfadeTotal - xfadeRemaining) / 2;
							var frames = n / 2;
							for (long f = 0; f < frames; f++)
							{
								var wTo = (float)(framesDone + f + 1) / framesTotal;
								if (wTo > 1f) wTo = 1f;
								var wFrom = 1f - wTo;
								short fL = 0, fR = 0, tL = 0, tR = 0;
								if (fromPcm != null && fadeFromPos + PcmFrameBytes <= fromPcm.Length)
								{
									fL = ReadShort(fromPcm, fadeFromPos);
									fR = ReadShort(fromPcm, fadeFromPos + 2);
									fadeFromPos += PcmFrameBytes;
								}
								else if (fadeFromLoop && fromPcm != null)
								{
									fadeFromPos = 0;
									if (fromPcm.Length >= PcmFrameBytes)
									{
										fL = ReadShort(fromPcm, 0);
										fR = ReadShort(fromPcm, 2);
										fadeFromPos = PcmFrameBytes;
									}
								}
								if (fadeToPos + PcmFrameBytes <= toPcm.Length)
								{
									tL = ReadShort(toPcm, fadeToPos);
									tR = ReadShort(toPcm, fadeToPos + 2);
									fadeToPos += PcmFrameBytes;
								}
								else if (fadeToLoop && toPcm.Length >= PcmFrameBytes)
								{
									// 目标是循环段：淡入期间就到达循环点则从头继续。
									fadeToPos = 0;
									tL = ReadShort(toPcm, 0);
									tR = ReadShort(toPcm, 2);
									fadeToPos = PcmFrameBytes;
								}
								var mixedL = (int)Math.Round((fL * wFrom + tL * wTo) * (gain * speechGain));
								var mixedR = (int)Math.Round((fR * wFrom + tR * wTo) * (gain * speechGain));
								if (mixedL > short.MaxValue) mixedL = short.MaxValue;
								else if (mixedL < short.MinValue) mixedL = short.MinValue;
								if (mixedR > short.MaxValue) mixedR = short.MaxValue;
								else if (mixedR < short.MinValue) mixedR = short.MinValue;
								WriteShort(buffer, offset + (int)f * PcmFrameBytes, (short)mixedL);
								WriteShort(buffer, offset + (int)f * PcmFrameBytes + 2, (short)mixedR);
								// speechGain 按 short 推进（与 ApplyCueGain 一致）。
								for (var c = 0; c < 2 && speechRampRemaining > 0; c++)
								{
									speechGain += speechRampStep;
									speechRampRemaining--;
									if (speechRampRemaining == 0)
									{
										speechGain = speechTarget;
										speechRampStep = 0f;
									}
								}
							}
							// n 是 short 数（输出 buffer 按 short 对齐），消费统计与 Read 返回值都以字节计。
							var nBytes = n * 2;
							xfadeRemaining -= n;
							consumed += nBytes;
							if (!fadeFromLoop)
								Interlocked.Add(ref introConsumed, nBytes);
							if (xfadeRemaining <= 0)
							{
								fadeFromPcm = null;
								fadeToPcm = null;
								pos = fadeToPos;
								fadeToPos = 0;
								stage = crossfadeNextStage;
								if (stage == Stage.Done)
									Complete();
							}
							return nBytes;
						}
						case Stage.Waiting:
						{
							if (speakingDone != 0)
							{
								pos = 0;
								stage = outro != null ? Stage.Outro : Stage.Done;
								if (stage == Stage.Done)
									Complete();
								continue;
							}
							return 0;
						}
						default:
							return 0;
						}
					}
				}
			}

			private static int AlignTake(int available, int length)
			{
				var take = Math.Min(available, length);
				return take - (take % PcmFrameBytes);
			}

			private void Complete()
			{
				stage = Stage.Done;
				completion.TrySetResult(true);
			}

			public void Dispose()
			{
				lock (sync)
				{
					disposed = true;
					intro = null;
					loop = null;
					outro = null;
					fadeFromPcm = null;
					fadeToPcm = null;
				}
				completion.TrySetResult(true);
			}
		}

		// ── 非阻塞音源（与 ChatBridge TtsSource 同构） ─────────────────────

		/// <summary>
		/// 后台线程把 ffmpeg stdout 预读进环形队列，Read 只做内存拷贝：
		/// 队列空就返回 0，绝不阻塞 MergePipe 里的其它音源（音乐 / 另一条语音轨）。
		/// 数据为 48kHz/16bit/立体声 PCM，gain 按采样点缩放。
		/// </summary>
		private sealed class NewsSource : IAudioPassiveProducer, IDisposable
		{
			private const int MaxPending = 8 * 1024 * 1024;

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

			public NewsSource(Stream stream, float gain, Action onEnd)
			{
				this.stream = stream;
				this.gain = gain;
				this.onEnd = onEnd;
				readerThread = new Thread(ReadLoop)
				{
					IsBackground = true,
					Name = "feedline-news-reader",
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

			public long Consumed => Interlocked.Read(ref consumed);
			public long Produced => Interlocked.Read(ref produced);
			/// <summary>ffmpeg stdout 已读到 EOF（全部转码音频已进入预读队列）。</summary>
			public bool Eof => eof;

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
				if (eof && Interlocked.Exchange(ref ended, 1) == 0)
					onEnd();
				return 0;
			}

			public void Dispose()
			{
				disposed = true;
				try { stream.Dispose(); } catch { }
				try { readerThread.Join(TimeSpan.FromSeconds(1)); } catch { }
			}
		}
	}
}
