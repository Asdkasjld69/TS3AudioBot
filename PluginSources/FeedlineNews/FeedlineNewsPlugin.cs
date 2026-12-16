// FeedlineNews — TS3AudioBot 插件
//
// 独立的“新闻语音轨道”：
//   feedlined (HTTP webhook) -> 本插件队列 -> DeepSeek TTS API 合成
//   -> ffmpeg 转 48kHz/16bit/立体声 PCM -> 并入 Player.MergePipe 与音乐混音。
//
// 与 ChatBridge 的 DeepSeek TTS 轨道上下游一致：
//   上游  DeepSeek TTS (/v1/tools/tts，24kHz/16bit/单声道 PCM) + ffmpeg 转码；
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
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using TS3AudioBot;
using TS3AudioBot.Audio;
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

		// ── DeepSeek TTS（与 ChatBridge 同一接口与凭据）──
		private const string TtsEndpoint = "https://api.deepseek.com/v1/tools/tts";
		private const string TtsDefaultVoice = "stella";
		private const int TtsSampleRate = 24000;
		private const int TtsMaxChars = 1000;
		private static readonly TimeSpan TtsSynthesizeTimeout = TimeSpan.FromSeconds(45);
		private static readonly string TtsSecretsFile =
			Path.Combine("/var/lib/ts3ab-codewhale", "secrets", "secrets.json");
		private static readonly HttpClient TtsHttp =
			new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

		private readonly Player player;
		private readonly PlayManager playManager;
		private readonly TSLib.Full.Book.Connection book;
		private readonly IAudioPassiveConsumer sink;
		private readonly string ffmpegPath;
		private readonly string settingsFile;
		private readonly string chatBridgeSettingsFile;

		private PluginSettings settings = new PluginSettings();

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

			Log.Info("FeedlineNews 已启用：webhook {0}，TTS {1}（语音 {2}），队列上限 {3}",
				settings.Listen + settings.Path, TtsEndpoint, settings.Voice, settings.MaxQueue);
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
			/// <summary>DeepSeek TTS 音色：stella（女声，默认）或 tide（男声）。</summary>
			public string Voice { get; set; } = TtsDefaultVoice;
			public float DuckMusicFactor { get; set; } = DefaultDuckMusicFactor;
			public int MaxQueue { get; set; } = 50;
			public int MaxTitleChars { get; set; } = 200;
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
				if (loaded.MaxQueue >= 1) settings.MaxQueue = loaded.MaxQueue;
				if (loaded.MaxTitleChars >= 20) settings.MaxTitleChars = loaded.MaxTitleChars;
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
				Announcement? ann = null;
				lock (queueLock)
				{
					while (queue.Count == 0 && !queueClosed && !ct.IsCancellationRequested)
					{
						try { Monitor.Wait(queueLock, 250); }
						catch (ThreadInterruptedException) { break; }
					}
					if (ct.IsCancellationRequested || (queueClosed && queue.Count == 0))
						break;
					if (queue.First != null)
					{
						ann = queue.First.Value;
						queue.RemoveFirst();
					}
				}
				if (ann == null)
					continue;
				try
				{
					ProcessAnnouncement(ann, ct);
				}
				catch (Exception ex)
				{
					Log.Warn(ex, "FeedlineNews: 播报失败 [{0}] {1}", ann.SourceName, Short(ann.Title, 40));
				}
			}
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

		private void ProcessAnnouncement(Announcement ann, CancellationToken ct)
		{
			if (!sink.Active)
			{
				Log.Info("FeedlineNews: bot 当前不发送语音，跳过 [{0}] {1}",
					ann.SourceName, Short(ann.Title, 40));
				return;
			}
			// 频道内没有其他人时不播报：避免对空气合成、消耗 TTS 额度并压低正在播放的音乐。
			if (!HasOtherClientInOwnChannel())
			{
				Log.Info("FeedlineNews: 频道内没有其他用户，跳过 [{0}] {1}",
					ann.SourceName, Short(ann.Title, 40));
				return;
			}
			// 用户手动暂停音乐时不强播，避免覆盖用户的暂停意图；下一条继续尝试。
			if (playManager.IsPlaying && player.Paused)
			{
				Log.Info("FeedlineNews: 音乐处于暂停状态，跳过 [{0}] {1}",
					ann.SourceName, Short(ann.Title, 40));
				return;
			}

			var voice = settings.Voice;
			var input = Path.Combine(Path.GetTempPath(),
				"feedline-news-" + Guid.NewGuid().ToString("N") + ".tts");
			Process? ffmpeg = null;
			NewsSource? source = null;
			var holder = new object();
			var held = false;
			try
			{
				var t0 = DateTime.UtcNow;
				if (!Synthesize(ann.Title, voice, input, out var isWav, ct))
				{
					Log.Warn("FeedlineNews: TTS 合成失败，跳过 [{0}] {1}",
						ann.SourceName, Short(ann.Title, 40));
					return;
				}
				if (ct.IsCancellationRequested)
					return;
				var audioSeconds = AudioDurationSeconds(input, isWav);
				if (audioSeconds <= 0)
					audioSeconds = 3.0;

				if (playManager.IsPlaying && player.Paused)
				{
					Log.Info("FeedlineNews: 合成期间音乐被暂停，跳过 [{0}] {1}",
						ann.SourceName, Short(ann.Title, 40));
					return;
				}

				ffmpeg = StartFfmpeg(input, isWav);
				var volume = ReadSharedTtsVolume();
				var gain = AudioValues.HumanVolumeToFactor(volume);
				var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				source = new NewsSource(ffmpeg.StandardOutput.BaseStream, gain,
					() => done.TrySetResult(true));
				var musicOn = playManager.IsPlaying;

				player.MergePipe.Add(source);
				player.HoldTimePipeActive(holder, musicOn);
				player.HoldMusicDucked(holder, settings.DuckMusicFactor);
				held = true;

				Log.Info("FeedlineNews: 新闻播报 [{0}]「{1}」（语音 {2}，音量 {3:0.#}，时长 {4:0.#}s，{5}）",
					ann.SourceName, Short(ann.Title, 60), voice, volume, audioSeconds,
					musicOn ? "与音乐混音，音乐压低" : "当前无音乐");

				var deadline = DateTime.UtcNow.AddSeconds(audioSeconds + 30);
				while (!done.Task.IsCompleted && !ct.IsCancellationRequested)
				{
					if (done.Task.Wait(250))
						break;
					if (DateTime.UtcNow >= deadline)
					{
						Log.Warn("FeedlineNews: 播报超时 [{0}] {1}", ann.SourceName, Short(ann.Title, 40));
						break;
					}
					if (player.Paused && !playManager.IsPlaying)
						player.Paused = false;
					else if (player.Paused && playManager.IsPlaying)
					{
						Log.Info("FeedlineNews: 音乐被暂停，中止本条 [{0}] {1}",
							ann.SourceName, Short(ann.Title, 40));
						break;
					}
				}

				if (done.Task.IsCompleted)
				{
					Log.Info("FeedlineNews: 播报完成「{0}」（{1:0.0}s，消费 {2}/{3} 字节）",
						Short(ann.Title, 60), (DateTime.UtcNow - t0).TotalSeconds,
						source.Consumed, source.Produced);
				}
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: 播报异常 [{0}] {1}", ann.SourceName, Short(ann.Title, 40));
			}
			finally
			{
				if (source != null)
				{
					try { player.MergePipe.Remove(source); } catch { }
					try { source.Dispose(); } catch { }
				}
				if (held)
				{
					try { player.ReleaseMusicDucked(holder); } catch { }
					try { player.ReleaseTimePipeActive(holder, playManager.IsPlaying); } catch { }
				}
				if (ffmpeg != null)
				{
					try { if (!ffmpeg.HasExited) ffmpeg.Kill(); } catch { }
					try { ffmpeg.Dispose(); } catch { }
				}
				try { if (File.Exists(input)) File.Delete(input); } catch { }
			}
		}

		// ── 语音选择与合成（DeepSeek TTS） ─────────────────────────────────

		/// <summary>
		/// 音色名解析，与 ChatBridge 一致：stella（女声，默认）/ tide（男声），
		/// 也接受 female/male/女/男 等别名；未知音色降级为默认音色。
		/// </summary>
		private static string NormalizeVoice(string? voice, out bool fellBack)
		{
			fellBack = false;
			if (string.IsNullOrWhiteSpace(voice))
				return TtsDefaultVoice;
			switch (voice.Trim().ToLowerInvariant())
			{
			case "stella":
			case "female":
			case "女":
			case "女声":
				return "stella";
			case "tide":
			case "male":
			case "男":
			case "男声":
				return "tide";
			default:
				fellBack = true;
				return TtsDefaultVoice;
			}
		}

		private bool Synthesize(string text, string voice, string outputPath, out bool isWav, CancellationToken ct)
		{
			isWav = false;
			try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
			try
			{
				var key = ReadApiKey();
				var body = text.Length > TtsMaxChars ? text.Substring(0, TtsMaxChars) : text;
				var payload = JsonConvert.SerializeObject(new Dictionary<string, object>
				{
					["text"] = body,
					["voice_id"] = voice,
					["format"] = "pcm",
					["filter_markdown"] = true,
				});

				using var synth = CancellationTokenSource.CreateLinkedTokenSource(ct);
				synth.CancelAfter(TtsSynthesizeTimeout);
				using var request = new HttpRequestMessage(HttpMethod.Post, TtsEndpoint);
				request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
				request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
				using var response = TtsHttp
					.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, synth.Token)
					.ConfigureAwait(false).GetAwaiter().GetResult();

				if (!response.IsSuccessStatusCode)
				{
					var detail = string.Empty;
					try
					{
						detail = response.Content.ReadAsStringAsync()
							.ConfigureAwait(false).GetAwaiter().GetResult();
					}
					catch { }
					Log.Warn("FeedlineNews: TTS 合成失败（HTTP {0}）：{1}",
						(int)response.StatusCode, Short(detail, 200));
					return false;
				}

				var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
				var bytes = response.Content.ReadAsByteArrayAsync()
					.ConfigureAwait(false).GetAwaiter().GetResult();
				var expectedLength = response.Content.Headers.ContentLength;
				if (bytes.Length == 0)
				{
					Log.Warn("FeedlineNews: TTS 没有返回音频");
					return false;
				}
				if (expectedLength.HasValue && expectedLength.Value != bytes.Length)
				{
					Log.Warn("FeedlineNews: TTS 音频被中途截断（{0}/{1} 字节）",
						bytes.Length, expectedLength.Value);
					return false;
				}

				isWav = mediaType.IndexOf("wav", StringComparison.OrdinalIgnoreCase) >= 0
					|| (bytes.Length > 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F');
				File.WriteAllBytes(outputPath, bytes);
				return true;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				Log.Info("FeedlineNews: TTS 合成已取消");
				return false;
			}
			catch (OperationCanceledException)
			{
				Log.Warn("FeedlineNews: TTS 合成超时（>{0:0}s）", TtsSynthesizeTimeout.TotalSeconds);
				return false;
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: DeepSeek TTS 合成失败");
				return false;
			}
		}

		private static string ReadApiKey()
		{
			var env = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
			if (!string.IsNullOrWhiteSpace(env))
				return env.Trim();

			try
			{
				if (File.Exists(TtsSecretsFile))
				{
					var secrets = JsonConvert.DeserializeObject<TtsSecrets>(File.ReadAllText(TtsSecretsFile));
					if (secrets?.Entries != null
						&& secrets.Entries.TryGetValue("deepseek", out var stored)
						&& !string.IsNullOrWhiteSpace(stored))
						return stored.Trim();
				}
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "FeedlineNews: 读取 TTS 凭据失败（{0}）", TtsSecretsFile);
			}

			throw new InvalidOperationException(
				"找不到 DeepSeek API key（设置 DEEPSEEK_API_KEY，或写入 " + TtsSecretsFile + "）。");
		}

		private sealed class TtsSecrets
		{
			[JsonProperty("entries")] public Dictionary<string, string>? Entries { get; set; }
		}

		/// <summary>按返回内容估算音频时长：WAV 读头，裸 PCM 按 24kHz/16bit/单声道换算。</summary>
		private static double AudioDurationSeconds(string path, bool isWav)
		{
			if (isWav)
			{
				var duration = WavDurationSeconds(path);
				if (duration > 0)
					return duration;
			}
			try
			{
				if (!File.Exists(path))
					return 0;
				return new FileInfo(path).Length / (double)(TtsSampleRate * 2);
			}
			catch
			{
				return 0;
			}
		}

		/// <summary>读 WAV 头的 byteRate/data 长度估算时长；读不出返回 0。</summary>
		private static double WavDurationSeconds(string wavPath)
		{
			try
			{
				if (!File.Exists(wavPath))
					return 0;
				using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				var head = new byte[44];
				if (fs.Read(head, 0, head.Length) < 44)
					return 0;
				if (head[0] != 'R' || head[1] != 'I' || head[2] != 'F' || head[3] != 'F'
					|| head[8] != 'W' || head[9] != 'A' || head[10] != 'V' || head[11] != 'E')
					return 0;
				var byteRate = BitConverter.ToInt32(head, 28);
				var dataSize = BitConverter.ToInt32(head, 40);
				if (byteRate <= 0 || dataSize <= 0)
				{
					var total = fs.Length - 44;
					if (byteRate <= 0) byteRate = 44100;
					return total / (double)byteRate;
				}
				return dataSize / (double)byteRate;
			}
			catch
			{
				return 0;
			}
		}

		// ── ffmpeg 转码（与 ChatBridge TtsSpeaker 同一管道） ────────────────

		private Process StartFfmpeg(string inputPath, bool isWav)
		{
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
			// DeepSeek TTS 的 pcm 是 24kHz/16bit/单声道裸流，没有容器头；
			// 若服务返回的是 wav（自带文件头），则让 ffmpeg 自己探测。
			if (!isWav)
			{
				psi.ArgumentList.Add("-f");
				psi.ArgumentList.Add("s16le");
				psi.ArgumentList.Add("-ar");
				psi.ArgumentList.Add(TtsSampleRate.ToString(CultureInfo.InvariantCulture));
				psi.ArgumentList.Add("-ac");
				psi.ArgumentList.Add("1");
			}
			psi.ArgumentList.Add("-i");
			psi.ArgumentList.Add(inputPath);
			foreach (var arg in new[] { "-ac", "2", "-ar", "48000", "-f", "s16le", "-acodec", "pcm_s16le", "pipe:1" })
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
				try { readerThread.Join(TimeSpan.FromSeconds(1)); } catch { }
			}
		}
	}
}
