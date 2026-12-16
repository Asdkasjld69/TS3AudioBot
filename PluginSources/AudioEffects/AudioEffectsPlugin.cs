// AudioEffects — TS3AudioBot 音频效果链插件
//
// 插在 AVE（AdaptiveVolumeEqualizer）下游、EncoderPipe 之前的总轨节点上，
// 音乐和 TTS 播报在 MergePipe 混成同一路流后都会经过这里。
//
// 设计要点：
//  - 固定效果链顺序：EQ → Reverb → Distortion → Compressor → Master → Limiter。
//    每个模块可单独开关，全部关闭时按原样直通（不改一个字节）。
//  - 音频线程不做分配、不拿锁；参数由指令线程写入 volatile 字段，
//    音频线程在块边界读取，并通过 Version 计数决定是否重算滤波器系数。
//  - 所有参数都登记在 FxCatalog 里：指令、预设、AI 查询共用同一份目录，
//    因此新参数只要登记一次就同时获得查询/设置/持久化能力。
//  - 输入假定为 48000 Hz / 立体声 / 16-bit LE PCM（与 EncoderPipe 的
//    OpusMusic 输入一致）。跨 Write 的不足一帧的残余字节会被缓存，保证
//    左右声道交错不会错位。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NLog;
using TS3AudioBot;
using TS3AudioBot.Audio;
using TS3AudioBot.CommandSystem;
using TS3AudioBot.Config;
using TS3AudioBot.Plugins;
using TSLib.Audio;

namespace AudioEffects
{
	public sealed class AudioEffectsPlugin : IBotPlugin
	{
		private static readonly Logger Log = PluginExtensions.GetLogger();
		private const string SettingsFileName = "AudioEffects.settings.json";

		private readonly Player player;
		private readonly PlayManager playManager;
		private readonly FxParams settings;
		private readonly EffectChainPipe pipe;
		private readonly string settingsFile;
		private readonly object settingsLock = new object();

		private IAudioActiveProducer? upstream;
		private bool initialized;
		private string currentPreset = "default";
		private Thread? tailThread;
		private volatile bool tailLoopRunning;

		public AudioEffectsPlugin(Player player, PlayManager playManager, ConfRoot confRoot)
		{
			this.player = player ?? throw new ArgumentNullException(nameof(player));
			this.playManager = playManager ?? throw new ArgumentNullException(nameof(playManager));
			settings = new FxParams();
			FxCatalog.ResetDefaults(settings);
			pipe = new EffectChainPipe(settings);
			settingsFile = ResolveSettingsFile(confRoot);
		}

		public void Initialize()
		{
			if (initialized)
				return;
			initialized = true;

			LoadSettings();

			playManager.BeforeResourceStarted += OnBeforeResourceStarted;

			// 永远插在 EncoderPipe 前，也就是链尾：AVE 无论先加载还是后加载都在我们上游。
			if (!TryAttachBeforeEncoder())
			{
				Log.Error("AudioEffects: 找不到 EncoderPipe 前的插入点，效果器未接入。");
				initialized = false;
				playManager.BeforeResourceStarted -= OnBeforeResourceStarted;
				return;
			}

			tailLoopRunning = true;
			tailThread = new Thread(TailLoop) { IsBackground = true, Name = "AudioEffects-tail" };
			tailThread.Start();

			Log.Info("AudioEffects 已接入输出链（预设：{0}，效果链：{1}）",
				currentPreset, settings.ChainEnabled ? "on" : "off");
		}

		public void Dispose()
		{
			if (!initialized)
				return;
			initialized = false;

			tailLoopRunning = false;
			try { tailThread?.Join(500); } catch { /* ignore */ }
			tailThread = null;

			playManager.BeforeResourceStarted -= OnBeforeResourceStarted;
			Detach();
		}

		private Task OnBeforeResourceStarted(object? sender, PlayInfoEventArgs e)
		{
			// 换歌/停止后清空混响尾音、滤波器与动态状态，避免上一首的残留。
			pipe.RequestReset();
			return Task.CompletedTask;
		}

		/// <summary>
		/// 混响尾音排空线程。
		///
		/// TimePipe 暂停或没有新数据时不会调用 Write，混响状态就会被冻结在最后一
		/// 块里（用户听到的就是 TTS 念完后尾音被硬截断）。这里只在“当前没有音乐
		/// 在播”时，按 20ms 的节奏向效果链喂静音块，让混响尾音自然衰减到听不见；
		/// 音乐播放期间管线本身在持续出块，不需要也不应该由这里插手。
		///
		/// player.Paused 为 true（TTS 结束或无音乐时的暂停态）用正常节奏；管道仍
		/// 在空转但没数据（例如歌单自然结束）则用更保守的空闲阈值，避免在 TTS
		/// 正常吐字的间隙里误插块。
		/// </summary>
		private void TailLoop()
		{
			while (tailLoopRunning)
			{
				try
				{
					if (!playManager.IsPlaying)
					{
						if (player.Paused)
							pipe.TryPumpTail(20);
						else
							pipe.TryPumpTail(60);
					}
				}
				catch
				{
					// A fault in the tail pump must never take down playback.
				}
				Thread.Sleep(5);
			}
		}

		// ------------------------------------------------------------ chain wiring

		private bool TryAttachBeforeEncoder()
		{
			var encoder = player.EncoderPipe;
			IAudioActiveProducer? node = player.StallCheckPipe;
			var seen = new HashSet<IAudioActiveProducer>();
			while (node != null && seen.Add(node))
			{
				var next = node.OutStream;
				if (ReferenceEquals(next, encoder))
				{
					upstream = node;
					pipe.OutStream = encoder;
					node.OutStream = pipe;
					return true;
				}
				if (next is IAudioActiveProducer active && !ReferenceEquals(active, node))
					node = active;
				else
					break;
			}
			return false;
		}

		private void Detach()
		{
			if (upstream != null && ReferenceEquals(upstream.OutStream, pipe))
			{
				upstream.OutStream = pipe.OutStream;
				upstream = null;
				pipe.OutStream = null;
				return;
			}

			// 加载顺序可能被其他后来插入的管道改变，沿链重新找一次。
			var encoder = player.EncoderPipe;
			IAudioActiveProducer? node = player.StallCheckPipe;
			var seen = new HashSet<IAudioActiveProducer>();
			while (node != null && seen.Add(node))
			{
				var next = node.OutStream;
				if (ReferenceEquals(next, pipe))
				{
					node.OutStream = pipe.OutStream;
					pipe.OutStream = null;
					break;
				}
				if (next is IAudioActiveProducer active && !ReferenceEquals(active, node))
					node = active;
				else
					break;
			}
			upstream = null;
		}

		// ------------------------------------------------------------ persistence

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
				{
					currentPreset = "default";
					return;
				}

				var loaded = JsonConvert.DeserializeObject<FxSettingsFile>(File.ReadAllText(settingsFile));
				if (loaded is null)
					return;

				settings.ChainEnabled = loaded.Enabled;
				if (loaded.Values != null)
				{
					foreach (var kv in loaded.Values)
					{
						var key = kv.Key.Trim().ToLowerInvariant();
						if (key.EndsWith(".enabled"))
						{
							var mod = key.Substring(0, key.Length - ".enabled".Length);
							if (FxCatalog.TryGetModule(mod, out var module))
								module.SetEnabled(settings, kv.Value >= 0.5f);
						}
						else if (FxCatalog.TryGetParamByKey(key, out var param))
						{
							param.Set(settings, param.Clamp(kv.Value));
						}
					}
				}
				settings.Bump();
				currentPreset = string.IsNullOrWhiteSpace(loaded.Preset) ? "custom" : loaded.Preset;
				Log.Info("AudioEffects: 已载入设置 {0}", settingsFile);
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "AudioEffects: 无法读取设置 {0}，使用默认值。", settingsFile);
				FxCatalog.ResetDefaults(settings);
				currentPreset = "default";
			}
		}

		/// <summary>必须在 settingsLock 内调用。</summary>
		private void SaveSettings()
		{
			try
			{
				var file = new FxSettingsFile
				{
					Enabled = settings.ChainEnabled,
					Preset = currentPreset,
				};
				foreach (var mod in FxCatalog.Modules)
					file.Values[mod.Name + ".enabled"] = mod.GetEnabled(settings) ? 1f : 0f;
				foreach (var def in FxCatalog.Params)
					file.Values[def.Key] = def.Get(settings);

				var dir = Path.GetDirectoryName(settingsFile);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);

				// 临时文件 + 替换，避免写到一半崩溃留下半截 JSON。
				// 文件名带进程/线程信息意义不大；settingsLock 已串行化。
				var tmp = settingsFile + ".tmp";
				File.WriteAllText(tmp, JsonConvert.SerializeObject(file, Formatting.Indented));
				if (File.Exists(settingsFile))
					File.Replace(tmp, settingsFile, null);
				else
					File.Move(tmp, settingsFile);
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "AudioEffects: 无法保存设置 {0}", settingsFile);
			}
		}

		// ------------------------------------------------------------ commands

		[Command("fx")]
		[Usage("", "显示效果链状态。")]
		[Usage("<module> <param> <value>", "设置一个参数。")]
		[Usage("set <module> <param> <value>", "同上（显式写法）。")]
		[Usage("get <module> <param>", "读取一个参数。")]
		[Usage("preset <name>", "应用预设（default/parking/loudness/russian/deep/sharp）。")]
		[Usage("reset", "恢复默认参数并关闭全部效果。")]
		[Usage("params [module]", "列出全部或某个模块的参数、范围与说明。")]
		public string CommandFx(params string[] args)
		{
			var a = args ?? Array.Empty<string>();
			lock (settingsLock)
			{
				if (a.Length == 0)
					return BuildStatus();

				var head = a[0].Trim().ToLowerInvariant();
				switch (head)
				{
				case "help":
				case "?":
					return HelpText();

				case "on":
					return SetChain(true);

				case "off":
					return SetChain(false);

				case "toggle":
					return SetChain(!settings.ChainEnabled);

				case "preset":
					if (a.Length < 2)
						return ListPresets();
					return ApplyPresetByName(a[1]);

				case "reset":
				case "default":
					return ResetToDefaults();

				case "params":
					return DescribeParams(a.Length >= 2 ? a[1] : null);

				case "get":
					if (a.Length >= 3)
						return GetParameter(a[1], a[2]);
					if (a.Length == 2 && a[1].IndexOf('.') >= 0)
						return GetParameterByKey(a[1]);
					throw new CommandException("用法：!fx get <module> <param>", CommandExceptionReason.CommandError);

				case "set":
					if (a.Length < 4)
						throw new CommandException("用法：!fx set <module> <param> <value>", CommandExceptionReason.CommandError);
					return SetParameter(a[1], a[2], JoinArgs(a, 3));

				default:
					// 简写：!fx eq band1.gain -3
					if (FxCatalog.TryGetModule(head, out _))
					{
						if (a.Length == 1)
							return DescribeModule(head);
						if (a.Length == 2)
						{
							if (string.Equals(a[1].Trim(), "enabled", StringComparison.OrdinalIgnoreCase))
								return GetParameter(head, "enabled");
							return GetParameter(head, a[1]);
						}
						return SetParameter(head, a[1], JoinArgs(a, 2));
					}
					// 简写：!fx eq.band1.gain -3 / !fx eq.band1.gain
					if (head.IndexOf('.') >= 0)
					{
						if (a.Length == 1)
							return GetParameterByKey(head);
						return SetParameterByKey(head, JoinArgs(a, 1));
					}
					throw new CommandException("未知 fx 子命令：" + a[0] + "（用 !fx help 查看用法）", CommandExceptionReason.CommandError);
				}
			}
		}

		private static string JoinArgs(string[] args, int start)
		{
			if (start >= args.Length)
				return string.Empty;
			if (args.Length - start == 1)
				return args[start];
			return string.Join(" ", args, start, args.Length - start);
		}

		private string SetChain(bool enabled)
		{
			settings.ChainEnabled = enabled;
			settings.Bump();
			pipe.RequestReset();
			SaveSettings();
			return "音频效果链已" + (enabled ? "开启。" : "关闭。");
		}

		private string ResetToDefaults()
		{
			FxCatalog.ResetDefaults(settings);
			pipe.RequestReset();
			currentPreset = "default";
			SaveSettings();
			return "已恢复默认参数：全部效果关闭，参数回到出厂值。";
		}

		private string ApplyPresetByName(string name)
		{
			if (!FxCatalog.TryFindPreset(name, out var preset))
				throw new CommandException("未知预设：" + name + "（可用：" + FxCatalog.PresetListText + "）", CommandExceptionReason.CommandError);

			FxCatalog.ApplyPreset(settings, preset);
			pipe.RequestReset();
			currentPreset = preset.Name;
			SaveSettings();
			return "已应用预设 " + preset.Name + "：" + preset.Description;
		}

		private string GetParameter(string moduleName, string paramName)
		{
			var modName = moduleName.Trim().ToLowerInvariant();
			if (!FxCatalog.TryGetModule(modName, out var module))
				throw new CommandException("未知模块：" + moduleName + "（模块：" + FxCatalog.ModuleListText + "）", CommandExceptionReason.CommandError);

			var pName = paramName.Trim().ToLowerInvariant();
			if (pName == "enabled")
				return modName + ".enabled = " + (module.GetEnabled(settings) ? "on" : "off");

			if (!FxCatalog.TryGetParam(modName, pName, out var def))
				throw new CommandException("未知参数：" + modName + "." + pName + "（用 !fx params " + modName + " 查看）", CommandExceptionReason.CommandError);
			return DescribeParam(def);
		}

		private string GetParameterByKey(string key)
		{
			var k = key.Trim().ToLowerInvariant();
			if (k.EndsWith(".enabled"))
			{
				var mod = k.Substring(0, k.Length - ".enabled".Length);
				if (FxCatalog.TryGetModule(mod, out var module))
					return mod + ".enabled = " + (module.GetEnabled(settings) ? "on" : "off");
			}
			if (FxCatalog.TryGetParamByKey(k, out var def))
				return DescribeParam(def);
			throw new CommandException("未知参数：" + key + "（用 !fx params 查看全部参数）", CommandExceptionReason.CommandError);
		}

		private string SetParameter(string moduleName, string paramName, string valueText)
		{
			var modName = moduleName.Trim().ToLowerInvariant();
			if (!FxCatalog.TryGetModule(modName, out var module))
				throw new CommandException("未知模块：" + moduleName + "（模块：" + FxCatalog.ModuleListText + "）", CommandExceptionReason.CommandError);

			var pName = paramName.Trim().ToLowerInvariant();
			if (pName == "enabled")
			{
				var on = ParseBool(valueText);
				module.SetEnabled(settings, on);
				settings.Bump();
				pipe.RequestReset();
				currentPreset = "custom";
				SaveSettings();
				return modName + ".enabled = " + (on ? "on" : "off");
			}

			if (!FxCatalog.TryGetParam(modName, pName, out var def))
				throw new CommandException("未知参数：" + modName + "." + pName + "（用 !fx params " + modName + " 查看）", CommandExceptionReason.CommandError);

			var value = ParseParamValue(def, valueText);
			var wasEnabled = module.GetEnabled(settings);
			def.Set(settings, value);
			if (!wasEnabled)
				module.SetEnabled(settings, true);
			settings.Bump();
			if (!wasEnabled)
				pipe.RequestReset();
			currentPreset = "custom";
			SaveSettings();
			if (!wasEnabled)
				return "已设置 " + def.Key + " = " + def.Format(value) + "，并自动启用模块 " + modName + "。";
			return "已设置 " + def.Key + " = " + def.Format(value);
		}

		private string SetParameterByKey(string key, string valueText)
		{
			var k = key.Trim().ToLowerInvariant();
			var dot = k.IndexOf('.');
			if (dot <= 0 || dot >= k.Length - 1)
				throw new CommandException("参数键格式应为 <module>.<param>，例如 eq.band1.gain", CommandExceptionReason.CommandError);
			return SetParameter(k.Substring(0, dot), k.Substring(dot + 1), valueText);
		}

		private string BuildStatus()
		{
			var sb = new StringBuilder();
			sb.Append("音频效果链：").Append(settings.ChainEnabled ? "on" : "off");
			sb.Append("；预设：").Append(currentPreset);
			sb.Append("；模块：");
			foreach (var mod in FxCatalog.Modules)
				sb.Append(mod.Name).Append('=').Append(mod.GetEnabled(settings) ? "on" : "off").Append(' ');
			return sb.ToString().TrimEnd();
		}

		private static string HelpText()
		{
			return "音频效果链指令：\n"
				+ "!fx — 查看状态\n"
				+ "!fx on | off | toggle — 总开关\n"
				+ "!fx preset — 列出预设\n"
				+ "!fx preset <name> — 应用预设（default / parking / loudness / russian / deep / sharp）\n"
				+ "!fx reset — 恢复默认参数（全部效果关闭）\n"
				+ "!fx params [module] — 列出参数（当前值、范围、默认值、说明）\n"
				+ "!fx get <module> <param> — 读取参数\n"
				+ "!fx set <module> <param> <value> — 设置参数\n"
				+ "!fx <module> <param> <value> — 简写\n"
				+ "!fx <module> <param> — 简写读取\n"
				+ "!fx <module> enabled on|off — 开关单个模块\n"
				+ "模块：" + FxCatalog.ModuleListText + "\n"
				+ "示例：!fx preset parking；!fx preset deep；!fx pitch semitones -4；!fx eq band1.gain 6";
		}

		private static string ListPresets()
		{
			var sb = new StringBuilder();
			sb.Append("可用预设（!fx preset <name>）：\n");
			foreach (var preset in FxCatalog.Presets)
			{
				sb.Append("  ").Append(preset.Name);
				if (preset.Aliases.Length > 0)
					sb.Append("（").Append(string.Join("/", preset.Aliases)).Append("）");
				sb.Append(" — ").Append(preset.Description).Append('\n');
			}
			sb.Append("  default — 全部效果关闭（等同 !fx reset）");
			return sb.ToString();
		}

		private string DescribeParams(string? moduleFilter)
		{
			var filter = moduleFilter?.Trim().ToLowerInvariant();
			if (!string.IsNullOrEmpty(filter) && !FxCatalog.TryGetModule(filter, out _))
				throw new CommandException("未知模块：" + moduleFilter + "（模块：" + FxCatalog.ModuleListText + "）", CommandExceptionReason.CommandError);

			var sb = new StringBuilder();
			bool firstModule = true;
			foreach (var mod in FxCatalog.Modules)
			{
				if (!string.IsNullOrEmpty(filter) && mod.Name != filter)
					continue;
				if (!firstModule)
					sb.Append('\n');
				firstModule = false;
				sb.Append('[').Append(mod.Name).Append("] (")
					.Append(mod.GetEnabled(settings) ? "on" : "off").Append(") ")
					.Append(mod.Description).Append('\n');
				foreach (var def in FxCatalog.Params)
				{
					if (def.Module != mod.Name)
						continue;
					sb.Append("  ").Append(def.Key).Append(" = ").Append(def.Format(def.Get(settings)));
					sb.Append("  [").Append(def.RangeText()).Append("，默认 ").Append(def.Format(def.DefaultValue)).Append("]");
					if (!string.IsNullOrEmpty(def.Description))
						sb.Append(' ').Append(def.Description);
					sb.Append('\n');
				}
			}
			if (sb.Length > 0 && sb[sb.Length - 1] == '\n')
				sb.Length--;
			return sb.ToString();
		}

		private string DescribeModule(string moduleName)
		{
			var sb = new StringBuilder();
			var mod = FxCatalog.GetModule(moduleName);
			sb.Append('[').Append(mod.Name).Append("] (")
				.Append(mod.GetEnabled(settings) ? "on" : "off").Append(") ")
				.Append(mod.Description).Append('\n');
			foreach (var def in FxCatalog.Params)
			{
				if (def.Module != mod.Name)
					continue;
				sb.Append("  ").Append(def.Name).Append(" = ").Append(def.Format(def.Get(settings)))
					.Append("  [").Append(def.RangeText()).Append("，默认 ").Append(def.Format(def.DefaultValue)).Append("]")
					.Append(' ').Append(def.Description).Append('\n');
			}
			return sb.ToString().TrimEnd();
		}

		private string DescribeParam(ParamDef def)
		{
			return def.Key + " = " + def.Format(def.Get(settings))
				+ "（范围 " + def.RangeText() + "，默认 " + def.Format(def.DefaultValue) + "；" + def.Description + "）";
		}

		private static float ParseParamValue(ParamDef def, string text)
		{
			var raw = text.Trim();
			if (raw.Length == 0)
				throw new CommandException("缺少参数值：" + def.Key, CommandExceptionReason.CommandError);

			if (def.Kind == ParamKind.Bool)
				return ParseBool(raw) ? 1f : 0f;

			if (def.Kind == ParamKind.Enum)
			{
				for (int i = 0; i < def.Options.Length; i++)
				{
					if (string.Equals(def.Options[i], raw, StringComparison.OrdinalIgnoreCase))
						return i;
				}
				if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var enumNum))
				{
					var idx = (int)Math.Round(enumNum);
					if (idx >= 0 && idx < def.Options.Length)
						return idx;
				}
				throw new CommandException(def.Key + " 可选值：" + string.Join("|", def.Options), CommandExceptionReason.CommandError);
			}

			if (!TryParseNumber(raw, out var value))
				throw new CommandException("无法解析数值：" + text + "（参数 " + def.Key + "）", CommandExceptionReason.CommandError);

			if (value < def.Min || value > def.Max)
				throw new CommandException(def.Key + " 超出范围 " + def.RangeText() + "，收到 " + raw, CommandExceptionReason.CommandError);
			return value;
		}

		private static bool ParseBool(string text)
		{
			switch (text.Trim().ToLowerInvariant())
			{
			case "on":
			case "true":
			case "yes":
			case "1":
			case "开":
				return true;
			case "off":
			case "false":
			case "no":
			case "0":
			case "关":
				return false;
			default:
				throw new CommandException("无法解析开关值：" + text + "（可用 on/off）", CommandExceptionReason.CommandError);
			}
		}

		private static bool TryParseNumber(string text, out float value)
		{
			var s = text.Trim();
			var end = s.Length;
			while (end > 0 && char.IsLetter(s[end - 1]))
				end--;
			var suffix = s.Substring(end).Trim().ToLowerInvariant();
			var numPart = s.Substring(0, end).Trim();
			double multiplier = 1.0;
			if (suffix == "k" || suffix == "khz")
				multiplier = 1000.0;
			// 其余单位（db/hz/ms/x）只是装饰，数值含义由参数目录定义。
			if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
			{
				value = 0;
				return false;
			}
			var scaled = parsed * multiplier;
			if (double.IsNaN(scaled) || double.IsInfinity(scaled))
			{
				value = 0;
				return false;
			}
			value = (float)scaled;
			return true;
		}
	}

	// ---------------------------------------------------------------- settings data

	internal enum ParamKind
	{
		Float,
		Bool,
		Enum,
	}

	internal sealed class EqBandParams
	{
		public volatile int Type = 0;
		public volatile float Freq = 1000f;
		public volatile float Gain = 0f;
		public volatile float Q = 1f;
	}

	internal sealed class EqParams
	{
		public volatile bool Enabled = false;
		public readonly EqBandParams[] Bands = new EqBandParams[FxCatalog.BandCount];

		public EqParams()
		{
			for (int i = 0; i < Bands.Length; i++)
				Bands[i] = new EqBandParams();
		}
	}

	internal sealed class ReverbParams
	{
		public volatile bool Enabled = false;
		public volatile float Mix = 0.3f;
		public volatile float RoomSize = 0.5f;
		public volatile float Damp = 0.5f;
		public volatile float Width = 1f;
		public volatile float PreDelay = 20f;
		public volatile float Wet = 1f;
	}

	internal sealed class DistortionParams
	{
		public volatile bool Enabled = false;
		public volatile int Mode = 0;
		public volatile float Drive = 0f;
		public volatile float Tone = 12000f;
		public volatile float Output = 0f;
		public volatile float Mix = 1f;
	}

	internal sealed class CompressorParams
	{
		public volatile bool Enabled = false;
		public volatile float Threshold = -18f;
		public volatile float Ratio = 4f;
		public volatile float Attack = 10f;
		public volatile float Release = 200f;
		public volatile float Knee = 6f;
		public volatile float Makeup = 0f;
		public volatile float Mix = 1f;
	}

	internal sealed class PitchParams
	{
		public volatile bool Enabled = false;
		/// <summary>变调量（半音）。负值低沉，正值尖锐。</summary>
		public volatile float Semitones = 0f;
	}

	internal sealed class MasterParams
	{
		public volatile bool Enabled = false;
		public volatile float Gain = 0f;
	}

	internal sealed class LimiterParams
	{
		public volatile bool Enabled = false;
		public volatile float Ceiling = -1f;
		public volatile float Release = 100f;
	}

	internal sealed class FxParams
	{
		public volatile bool ChainEnabled = true;
		public readonly EqParams Eq = new EqParams();
		public readonly ReverbParams Reverb = new ReverbParams();
		public readonly DistortionParams Distortion = new DistortionParams();
		public readonly CompressorParams Compressor = new CompressorParams();
		public readonly PitchParams Pitch = new PitchParams();
		public readonly MasterParams Master = new MasterParams();
		public readonly LimiterParams Limiter = new LimiterParams();

		private int version;
		public int Version => Volatile.Read(ref version);
		public void Bump() => Interlocked.Increment(ref version);
	}

	internal sealed class ModuleDef
	{
		public readonly string Name;
		public readonly string Description;
		public readonly Func<FxParams, bool> GetEnabled;
		public readonly Action<FxParams, bool> SetEnabled;

		public ModuleDef(string name, string description, Func<FxParams, bool> get, Action<FxParams, bool> set)
		{
			Name = name;
			Description = description;
			GetEnabled = get;
			SetEnabled = set;
		}
	}

	internal sealed class ParamDef
	{
		public readonly string Module;
		public readonly string Name;
		public readonly string Key;
		public readonly ParamKind Kind;
		public readonly float Min;
		public readonly float Max;
		public readonly float DefaultValue;
		public readonly string Unit;
		public readonly string[] Options;
		public readonly string Description;
		public readonly Func<FxParams, float> Get;
		public readonly Action<FxParams, float> Set;

		public ParamDef(string module, string name, ParamKind kind, float min, float max, float defaultValue,
			string unit, string[] options, string description, Func<FxParams, float> get, Action<FxParams, float> set)
		{
			Module = module;
			Name = name;
			Key = module + "." + name;
			Kind = kind;
			Min = min;
			Max = max;
			DefaultValue = defaultValue;
			Unit = unit ?? string.Empty;
			Options = options ?? Array.Empty<string>();
			Description = description ?? string.Empty;
			Get = get;
			Set = set;
		}

		public float Clamp(float value)
		{
			if (Kind == ParamKind.Bool)
				return value >= 0.5f ? 1f : 0f;
			if (Kind == ParamKind.Enum)
			{
				var idx = (int)Math.Round(value);
				if (idx < 0) idx = 0;
				if (idx >= Options.Length) idx = Options.Length - 1;
				return idx;
			}
			if (value < Min) return Min;
			if (value > Max) return Max;
			return value;
		}

		public string Format(float value)
		{
			if (Kind == ParamKind.Bool)
				return value >= 0.5f ? "on" : "off";
			if (Kind == ParamKind.Enum)
			{
				var idx = (int)Math.Round(value);
				if (idx >= 0 && idx < Options.Length)
					return Options[idx];
				return idx.ToString(CultureInfo.InvariantCulture);
			}
			var v = Clamp(value);
			var text = v.ToString("0.###", CultureInfo.InvariantCulture);
			return string.IsNullOrEmpty(Unit) ? text : text + " " + Unit;
		}

		public string RangeText()
		{
			if (Kind == ParamKind.Bool)
				return "on|off";
			if (Kind == ParamKind.Enum)
				return string.Join("|", Options);
			return Format(Min) + ".." + Format(Max);
		}
	}

	internal sealed class PresetDef
	{
		public readonly string Name;
		public readonly string[] Aliases;
		public readonly string Description;
		public readonly Action<FxParams> Apply;

		public PresetDef(string name, string[] aliases, string description, Action<FxParams> apply)
		{
			Name = name;
			Aliases = aliases ?? Array.Empty<string>();
			Description = description;
			Apply = apply;
		}
	}

	internal static class FxCatalog
	{
		public const int BandCount = 8;

		public static readonly string[] EqTypeOptions = { "peak", "lowshelf", "highshelf", "lowpass", "highpass" };
		public static readonly string[] DistortionModeOptions = { "soft", "hard", "fold" };

		public static readonly ModuleDef[] Modules;
		public static readonly ParamDef[] Params;
		public static readonly PresetDef[] Presets;
		public const string ModuleListText = "eq pitch reverb distortion compressor master limiter";
		public const string PresetListText = "default, parking, loudness, russian, deep, sharp";

		private static readonly Dictionary<string, ModuleDef> ModuleByName =
			new Dictionary<string, ModuleDef>(StringComparer.OrdinalIgnoreCase);
		private static readonly Dictionary<string, ParamDef> ParamByKey =
			new Dictionary<string, ParamDef>(StringComparer.OrdinalIgnoreCase);
		private static readonly Dictionary<string, ParamDef> ParamByModuleName =
			new Dictionary<string, ParamDef>(StringComparer.OrdinalIgnoreCase);
		private static readonly Dictionary<string, PresetDef> PresetByName =
			new Dictionary<string, PresetDef>(StringComparer.OrdinalIgnoreCase);

		static FxCatalog()
		{
			Modules = new[]
			{
				new ModuleDef("eq", "8 段参数均衡器（每段可独立设置类型/频率/增益/Q）",
					s => s.Eq.Enabled, (s, v) => s.Eq.Enabled = v),
				new ModuleDef("pitch", "变调（相位声码器，按半音升降调，固定几十毫秒延迟）",
					s => s.Pitch.Enabled, (s, v) => s.Pitch.Enabled = v),
				new ModuleDef("reverb", "立体声混响（Freeverb 结构，可调房间大小/阻尼/预延迟/干湿）",
					s => s.Reverb.Enabled, (s, v) => s.Reverb.Enabled = v),
				new ModuleDef("distortion", "失真/炸麦（软削波/硬削波/折叠，带音色低通与干湿混合）",
					s => s.Distortion.Enabled, (s, v) => s.Distortion.Enabled = v),
				new ModuleDef("compressor", "立体声联动动态压缩（阈值/比率/起音/释放/拐点/补偿增益/混合）",
					s => s.Compressor.Enabled, (s, v) => s.Compressor.Enabled = v),
				new ModuleDef("master", "主增益（限幅器之前）",
					s => s.Master.Enabled, (s, v) => s.Master.Enabled = v),
				new ModuleDef("limiter", "最终峰值限幅器（保证不超过 ceiling）",
					s => s.Limiter.Enabled, (s, v) => s.Limiter.Enabled = v),
			};
			foreach (var mod in Modules)
				ModuleByName[mod.Name] = mod;

			var list = new List<ParamDef>();

			// EQ: 8 bands. Default types: band1 lowshelf, band8 highshelf, rest peak.
			for (int i = 0; i < BandCount; i++)
			{
				int band = i;
				var bandNumber = i + 1;
				string prefix = "band" + bandNumber.ToString(CultureInfo.InvariantCulture);
				int defaultType = i == 0 ? 1 /* lowshelf */ : (i == BandCount - 1 ? 2 /* highshelf */ : 0 /* peak */);
				float defaultFreq = i == 0 ? 80f
					: i == 1 ? 200f
					: i == 2 ? 500f
					: i == 3 ? 1000f
					: i == 4 ? 2500f
					: i == 5 ? 5000f
					: i == 6 ? 10000f
					: 12000f;
				float defaultQ = (i == 0 || i == BandCount - 1) ? 0.707f : 1f;

				list.Add(new ParamDef("eq", prefix + ".type", ParamKind.Enum, 0, EqTypeOptions.Length - 1, defaultType,
					"", EqTypeOptions, "第 " + bandNumber + " 段滤波器类型",
					s => s.Eq.Bands[band].Type, (s, v) => s.Eq.Bands[band].Type = (int)v));
				list.Add(new ParamDef("eq", prefix + ".freq", ParamKind.Float, 20f, 20000f, defaultFreq,
					"Hz", Array.Empty<string>(), "第 " + bandNumber + " 段中心/截止频率",
					s => s.Eq.Bands[band].Freq, (s, v) => s.Eq.Bands[band].Freq = v));
				list.Add(new ParamDef("eq", prefix + ".gain", ParamKind.Float, -24f, 24f, 0f,
					"dB", Array.Empty<string>(), "第 " + bandNumber + " 段增益（shelf/peak 有效）",
					s => s.Eq.Bands[band].Gain, (s, v) => s.Eq.Bands[band].Gain = v));
				list.Add(new ParamDef("eq", prefix + ".q", ParamKind.Float, 0.1f, 10f, defaultQ,
					"", Array.Empty<string>(), "第 " + bandNumber + " 段 Q 值（peak/lowpass/highpass 有效）",
					s => s.Eq.Bands[band].Q, (s, v) => s.Eq.Bands[band].Q = v));
			}

			list.Add(new ParamDef("pitch", "semitones", ParamKind.Float, -12f, 12f, 0f,
				"st", Array.Empty<string>(), "变调半音数：-12=低八度，+12=高八度（负低沉、正尖锐）",
				s => s.Pitch.Semitones, (s, v) => s.Pitch.Semitones = v));

			list.Add(new ParamDef("reverb", "mix", ParamKind.Float, 0f, 1f, 0.3f,
				"", Array.Empty<string>(), "干湿混合：0=全干，1=全湿",
				s => s.Reverb.Mix, (s, v) => s.Reverb.Mix = v));
			list.Add(new ParamDef("reverb", "roomsize", ParamKind.Float, 0f, 1f, 0.5f,
				"", Array.Empty<string>(), "房间大小/反馈量（越大尾音越长）",
				s => s.Reverb.RoomSize, (s, v) => s.Reverb.RoomSize = v));
			list.Add(new ParamDef("reverb", "damp", ParamKind.Float, 0f, 1f, 0.5f,
				"", Array.Empty<string>(), "高频阻尼（越大高频尾音衰减越快）",
				s => s.Reverb.Damp, (s, v) => s.Reverb.Damp = v));
			list.Add(new ParamDef("reverb", "width", ParamKind.Float, 0f, 1f, 1f,
				"", Array.Empty<string>(), "立体声宽度：0=单声道，1=全立体声",
				s => s.Reverb.Width, (s, v) => s.Reverb.Width = v));
			list.Add(new ParamDef("reverb", "predelay", ParamKind.Float, 0f, 200f, 20f,
				"ms", Array.Empty<string>(), "混响前延迟（毫秒）",
				s => s.Reverb.PreDelay, (s, v) => s.Reverb.PreDelay = v));
			list.Add(new ParamDef("reverb", "wet", ParamKind.Float, 0f, 2f, 1f,
				"", Array.Empty<string>(), "湿声线性增益",
				s => s.Reverb.Wet, (s, v) => s.Reverb.Wet = v));

			list.Add(new ParamDef("distortion", "mode", ParamKind.Enum, 0, DistortionModeOptions.Length - 1, 0,
				"", DistortionModeOptions, "削波方式：soft=tanh，hard=硬削波，fold=折叠失真",
				s => s.Distortion.Mode, (s, v) => s.Distortion.Mode = (int)v));
			list.Add(new ParamDef("distortion", "drive", ParamKind.Float, 0f, 36f, 0f,
				"dB", Array.Empty<string>(), "失真前级驱动增益（越大越炸）",
				s => s.Distortion.Drive, (s, v) => s.Distortion.Drive = v));
			list.Add(new ParamDef("distortion", "tone", ParamKind.Float, 200f, 20000f, 12000f,
				"Hz", Array.Empty<string>(), "失真后一阶低通截止频率",
				s => s.Distortion.Tone, (s, v) => s.Distortion.Tone = v));
			list.Add(new ParamDef("distortion", "output", ParamKind.Float, -24f, 24f, 0f,
				"dB", Array.Empty<string>(), "失真后输出增益",
				s => s.Distortion.Output, (s, v) => s.Distortion.Output = v));
			list.Add(new ParamDef("distortion", "mix", ParamKind.Float, 0f, 1f, 1f,
				"", Array.Empty<string>(), "干湿混合：0=原声，1=全失真",
				s => s.Distortion.Mix, (s, v) => s.Distortion.Mix = v));

			list.Add(new ParamDef("compressor", "threshold", ParamKind.Float, -60f, 0f, -18f,
				"dB", Array.Empty<string>(), "压缩阈值（超过即开始压缩）",
				s => s.Compressor.Threshold, (s, v) => s.Compressor.Threshold = v));
			list.Add(new ParamDef("compressor", "ratio", ParamKind.Float, 1f, 20f, 4f,
				"", Array.Empty<string>(), "压缩比（1=不压缩，20=重压）",
				s => s.Compressor.Ratio, (s, v) => s.Compressor.Ratio = v));
			list.Add(new ParamDef("compressor", "attack", ParamKind.Float, 0.1f, 200f, 10f,
				"ms", Array.Empty<string>(), "起音时间",
				s => s.Compressor.Attack, (s, v) => s.Compressor.Attack = v));
			list.Add(new ParamDef("compressor", "release", ParamKind.Float, 10f, 2000f, 200f,
				"ms", Array.Empty<string>(), "释放时间",
				s => s.Compressor.Release, (s, v) => s.Compressor.Release = v));
			list.Add(new ParamDef("compressor", "knee", ParamKind.Float, 0f, 24f, 6f,
				"dB", Array.Empty<string>(), "软拐点宽度（0=硬拐点）",
				s => s.Compressor.Knee, (s, v) => s.Compressor.Knee = v));
			list.Add(new ParamDef("compressor", "makeup", ParamKind.Float, -12f, 24f, 0f,
				"dB", Array.Empty<string>(), "压缩后补偿增益",
				s => s.Compressor.Makeup, (s, v) => s.Compressor.Makeup = v));
			list.Add(new ParamDef("compressor", "mix", ParamKind.Float, 0f, 1f, 1f,
				"", Array.Empty<string>(), "干湿混合：0=原声，1=全压缩",
				s => s.Compressor.Mix, (s, v) => s.Compressor.Mix = v));

			list.Add(new ParamDef("master", "gain", ParamKind.Float, -24f, 24f, 0f,
				"dB", Array.Empty<string>(), "主输出增益（位于限幅器之前）",
				s => s.Master.Gain, (s, v) => s.Master.Gain = v));

			list.Add(new ParamDef("limiter", "ceiling", ParamKind.Float, -24f, 0f, -1f,
				"dB", Array.Empty<string>(), "峰值上限（0 dBFS 为不削顶的理论最大值）",
				s => s.Limiter.Ceiling, (s, v) => s.Limiter.Ceiling = v));
			list.Add(new ParamDef("limiter", "release", ParamKind.Float, 1f, 1000f, 100f,
				"ms", Array.Empty<string>(), "限幅释放时间",
				s => s.Limiter.Release, (s, v) => s.Limiter.Release = v));

			Params = list.ToArray();
			foreach (var def in Params)
			{
				ParamByKey[def.Key] = def;
				ParamByModuleName[def.Module + "\u0001" + def.Name] = def;
			}

			Presets = new[]
			{
				new PresetDef("parking", new[] { "garage", "地下停车场", "停车场" },
					"地下停车场混响：大空间长尾混响 + 轻微去浑浊与高频衰减",
					p =>
					{
						Enable(p, "reverb", true);
						Set(p, "reverb.mix", 0.5f);
						Set(p, "reverb.roomsize", 0.93f);
						Set(p, "reverb.damp", 0.35f);
						Set(p, "reverb.width", 0.95f);
						Set(p, "reverb.predelay", 45f);
						Set(p, "reverb.wet", 1.8f);

						Enable(p, "eq", true);
						EqBand(p, 1, "highpass", 50f, 0f, 0.7f);
						EqBand(p, 2, "peak", 180f, 2.5f, 0.8f);
						EqBand(p, 3, "peak", 600f, -1.5f, 1.0f);
						EqBand(p, 8, "highshelf", 7000f, -2.0f, 0.707f);

						Enable(p, "limiter", true);
						Set(p, "limiter.ceiling", -0.5f);
						Set(p, "limiter.release", 150f);
					}),
				new PresetDef("loudness", new[] { "loudnesswar", "响度战争" },
					"响度战争：重压缩 + 并行失真 + 满推限幅，把整体响度拉到天花板",
					p =>
					{
						Enable(p, "eq", true);
						EqBand(p, 1, "lowshelf", 90f, 3f, 0.707f);
						EqBand(p, 8, "highshelf", 9000f, 3f, 0.707f);

						Enable(p, "distortion", true);
						Set(p, "distortion.mode", 0f /* soft */);
						Set(p, "distortion.drive", 6f);
						Set(p, "distortion.tone", 12000f);
						Set(p, "distortion.output", 0f);
						Set(p, "distortion.mix", 0.35f);

						Enable(p, "compressor", true);
						Set(p, "compressor.threshold", -18f);
						Set(p, "compressor.ratio", 8f);
						Set(p, "compressor.attack", 3f);
						Set(p, "compressor.release", 60f);
						Set(p, "compressor.knee", 4f);
						Set(p, "compressor.makeup", 18f);
						Set(p, "compressor.mix", 1f);

						Enable(p, "limiter", true);
						Set(p, "limiter.ceiling", -0.1f);
						Set(p, "limiter.release", 60f);
					}),
				new PresetDef("russian", new[] { "russianmic", "炸麦", "俄罗斯炸麦" },
					"俄罗斯炸麦：强低频 + fold 折叠失真（驱动 36 dB）+ 中频挖空 + 重压缩 + 主增益限幅",
					p =>
					{
						Enable(p, "eq", true);
						EqBand(p, 1, "lowshelf", 110f, 10f, 0.707f);
						EqBand(p, 2, "peak", 400f, -4f, 1.0f);
						EqBand(p, 3, "peak", 900f, -8f, 1.2f);
						EqBand(p, 8, "highshelf", 6000f, 4f, 0.707f);

						Enable(p, "distortion", true);
						Set(p, "distortion.mode", 2f /* fold */);
						Set(p, "distortion.drive", 36f);
						Set(p, "distortion.tone", 6000f);
						Set(p, "distortion.output", -3f);
						Set(p, "distortion.mix", 1f);

						Enable(p, "compressor", true);
						Set(p, "compressor.threshold", -30f);
						Set(p, "compressor.ratio", 16f);
						Set(p, "compressor.attack", 1f);
						Set(p, "compressor.release", 100f);
						Set(p, "compressor.knee", 2f);
						Set(p, "compressor.makeup", 16f);
						Set(p, "compressor.mix", 1f);

						Enable(p, "master", true);
						Set(p, "master.gain", 8f);

						Enable(p, "limiter", true);
						Set(p, "limiter.ceiling", -0.2f);
						Set(p, "limiter.release", 80f);
					}),
				new PresetDef("deep", new[] { "low", "低沉", "低音" },
					"低沉：整体降调 5 个半音（约 25% 音高下降）",
					p =>
					{
						Enable(p, "pitch", true);
						Set(p, "pitch.semitones", -5f);
						Enable(p, "limiter", true);
						Set(p, "limiter.ceiling", -0.5f);
						Set(p, "limiter.release", 120f);
					}),
				new PresetDef("sharp", new[] { "high", "尖锐", "高音" },
					"尖锐：整体升调 5 个半音（约 34% 音高上升）",
					p =>
					{
						Enable(p, "pitch", true);
						Set(p, "pitch.semitones", 5f);
						Enable(p, "limiter", true);
						Set(p, "limiter.ceiling", -0.5f);
						Set(p, "limiter.release", 120f);
					}),
			};
			foreach (var preset in Presets)
			{
				PresetByName[preset.Name] = preset;
				foreach (var alias in preset.Aliases)
					PresetByName[alias] = preset;
			}
		}

		public static void ResetDefaults(FxParams p)
		{
			foreach (var def in Params)
				def.Set(p, def.DefaultValue);
			foreach (var mod in Modules)
				mod.SetEnabled(p, false);
			p.ChainEnabled = true;
			p.Bump();
		}

		public static void ApplyPreset(FxParams p, PresetDef preset)
		{
			ResetDefaults(p);
			preset.Apply(p);
			p.Bump();
		}

		private static void Set(FxParams p, string key, float value)
		{
			if (ParamByKey.TryGetValue(key, out var def))
				def.Set(p, def.Clamp(value));
		}

		private static void Enable(FxParams p, string module, bool enabled)
		{
			if (ModuleByName.TryGetValue(module, out var mod))
				mod.SetEnabled(p, enabled);
		}

		/// <summary>band 为 1..8。</summary>
		private static void EqBand(FxParams p, int band, string type, float freq, float gain, float q)
		{
			var prefix = "eq.band" + band.ToString(CultureInfo.InvariantCulture);
			var typeIndex = 0f;
			for (int i = 0; i < EqTypeOptions.Length; i++)
			{
				if (string.Equals(EqTypeOptions[i], type, StringComparison.OrdinalIgnoreCase))
				{
					typeIndex = i;
					break;
				}
			}
			Set(p, prefix + ".type", typeIndex);
			Set(p, prefix + ".freq", freq);
			Set(p, prefix + ".gain", gain);
			Set(p, prefix + ".q", q);
		}

		public static bool TryGetModule(string name, out ModuleDef module)
			=> ModuleByName.TryGetValue(name.Trim(), out module!);

		public static ModuleDef GetModule(string name) => ModuleByName[name.Trim()];

		public static bool TryGetParam(string module, string name, out ParamDef def)
			=> ParamByModuleName.TryGetValue(module.Trim() + "\u0001" + name.Trim(), out def!);

		public static bool TryGetParamByKey(string key, out ParamDef def)
			=> ParamByKey.TryGetValue(key.Trim(), out def!);

		public static bool TryFindPreset(string name, out PresetDef preset)
		{
			var n = name.Trim();
			if (string.Equals(n, "default", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(n, "flat", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(n, "off", StringComparison.OrdinalIgnoreCase)
				|| n == "默认")
			{
				preset = new PresetDef("default", Array.Empty<string>(), "全部效果关闭", _ => { });
				return true;
			}
			return PresetByName.TryGetValue(n, out preset!);
		}
	}

	internal sealed class FxSettingsFile
	{
		public bool Enabled { get; set; } = true;
		public string Preset { get; set; } = "default";
		public Dictionary<string, float> Values { get; set; } = new Dictionary<string, float>();
	}

	// ---------------------------------------------------------------- audio pipe

	internal sealed class EffectChainPipe : IAudioPipe
	{
		public const int SampleRate = 48000;
		public const int Channels = 2;
		private const int FrameBytes = 4;

		private readonly FxParams p;
		private readonly BiquadCoeffs[] eqCoeff = new BiquadCoeffs[FxCatalog.BandCount];
		private readonly BiquadState[] eqState = new BiquadState[FxCatalog.BandCount * Channels];
		private readonly ReverbDsp reverb = new ReverbDsp();
		private readonly DistortionDsp distortion = new DistortionDsp();
		private readonly CompressorDsp compressor = new CompressorDsp();
		private readonly PitchDsp pitch = new PitchDsp();
		private readonly LimiterDsp limiter = new LimiterDsp();

		private const int TailFrames = 960; // 20ms @ 48kHz
		private const int TailBlockBytes = TailFrames * FrameBytes;
		private const int TailMaxBlocks = 1000; // 20s safety bound
		private const int TailQuietBlocks = 8;
		private const int TailQuietPeak = 4; // ~-78 dBFS

		// Serializes DSP state and writes to OutStream between the pipeline thread
		// (Write) and the tail pump thread (TryPumpTail). The pump only runs while
		// the pipeline is idle, so contention is negligible.
		private readonly object processLock = new object();
		private readonly byte[] pumpBlock = new byte[TailBlockBytes];
		private int appliedVersion = -1;
		private int resetRequested;
		private float[] work = new float[4096];
		private readonly byte[] carry = new byte[FrameBytes];
		private int carryLen;
		private byte[] combine = new byte[8192];
		private long lastOutputTimestamp;
		private volatile bool tailPending;
		private int tailQuietCount;
		private int tailBlockCount;
		private bool lastPitchOn;

		public EffectChainPipe(FxParams parameters)
		{
			p = parameters;
		}

		public IAudioPassiveConsumer? OutStream { get; set; }
		public bool Active => OutStream?.Active ?? false;

		public void RequestReset()
		{
			Interlocked.Exchange(ref resetRequested, 1);
			tailPending = false;
		}

		public void Write(Span<byte> data, Meta? meta)
		{
			lock (processLock)
			{
				var outStream = OutStream;
				if (outStream is null)
					return;
				if (data.IsEmpty)
					return;

				bool chainOn = p.ChainEnabled;
				bool eqOn = chainOn && p.Eq.Enabled;
				bool reverbOn = chainOn && p.Reverb.Enabled;
				bool distOn = chainOn && p.Distortion.Enabled;
				bool pitchOn = chainOn && p.Pitch.Enabled;
				bool compOn = chainOn && p.Compressor.Enabled;
				bool masterOn = chainOn && p.Master.Enabled;
				bool limiterOn = chainOn && p.Limiter.Enabled;
				bool any = eqOn || reverbOn || pitchOn || distOn || compOn || masterOn || limiterOn;

				if (pitchOn != lastPitchOn)
				{
					lastPitchOn = pitchOn;
					if (pitchOn)
						pitch.Clear();
				}

				if (!any)
				{
					// 直通：如果之前留有不足一帧的残余，先把它们原样送出。
					if (carryLen > 0)
					{
						outStream.Write(carry.AsSpan(0, carryLen), meta);
						carryLen = 0;
					}
					outStream.Write(data, meta);
					lastOutputTimestamp = Stopwatch.GetTimestamp();
					tailPending = false;
					tailQuietCount = 0;
					tailBlockCount = 0;
					return;
				}

				if (Interlocked.Exchange(ref resetRequested, 0) != 0)
					ResetStates();

				var version = p.Version;
				if (version != appliedVersion)
				{
					UpdateEqCoefficients();
					appliedVersion = version;
				}

				if (carryLen == 0 && (data.Length % FrameBytes) == 0)
				{
					ProcessFrames(data, eqOn, reverbOn, pitchOn, distOn, compOn, masterOn, limiterOn);
					outStream.Write(data, meta);
				}
				else
				{
					// 需要跨 Write 拼帧。
					int total = carryLen + data.Length;
					if (combine.Length < total)
						combine = new byte[total];
					if (carryLen > 0)
						Buffer.BlockCopy(carry, 0, combine, 0, carryLen);
					data.CopyTo(combine.AsSpan(carryLen));
					int full = total - (total % FrameBytes);
					int leftover = total - full;

					if (full > 0)
					{
						ProcessFrames(combine.AsSpan(0, full), eqOn, reverbOn, pitchOn, distOn, compOn, masterOn, limiterOn);
						outStream.Write(combine.AsSpan(0, full), meta);
					}
					if (leftover > 0)
						Buffer.BlockCopy(combine, full, carry, 0, leftover);
					carryLen = leftover;
				}

				lastOutputTimestamp = Stopwatch.GetTimestamp();
				// Reverb carries energy across blocks and the pitch shifter holds a
				// fixed delay; either one needs draining if the upstream stops.
				tailPending = reverbOn || pitchOn;
				tailQuietCount = 0;
				tailBlockCount = 0;
			}
		}

		/// <summary>
		/// Feeds one 20ms silent block through the active chain to let the reverb tail
		/// decay, and writes the resulting block downstream. Returns true if a block
		/// was emitted.
		///
		/// Called from the plugin's tail thread only while no music is playing, and
		/// gated by <paramref name="minElapsedMs"/> since the last output block so it
		/// never interleaves with a still-active pipeline.
		/// </summary>
		public bool TryPumpTail(int minElapsedMs)
		{
			lock (processLock)
			{
				var outStream = OutStream;
				if (outStream is null || !outStream.Active)
					return false;
				if (!tailPending)
					return false;
				bool reverbOn = p.ChainEnabled && p.Reverb.Enabled && p.Reverb.Mix > 0f && p.Reverb.Wet > 0f;
				bool pitchOn = p.ChainEnabled && p.Pitch.Enabled;
				if (!reverbOn && !pitchOn)
				{
					tailPending = false;
					return false;
				}
				if (Interlocked.Exchange(ref resetRequested, 0) != 0)
				{
					ResetStates();
					tailPending = false;
					return false;
				}

				long now = Stopwatch.GetTimestamp();
				long elapsedMs = (now - lastOutputTimestamp) * 1000 / Stopwatch.Frequency;
				if (elapsedMs < minElapsedMs)
					return false;

				var version = p.Version;
				if (version != appliedVersion)
				{
					UpdateEqCoefficients();
					appliedVersion = version;
				}

				bool chainOn = p.ChainEnabled;
				bool eqOn = chainOn && p.Eq.Enabled;
				bool distOn = chainOn && p.Distortion.Enabled;
				bool compOn = chainOn && p.Compressor.Enabled;
				bool masterOn = chainOn && p.Master.Enabled;
				bool limiterOn = chainOn && p.Limiter.Enabled;

				Array.Clear(pumpBlock, 0, pumpBlock.Length);
				ProcessFrames(pumpBlock, eqOn, reverbOn, pitchOn, distOn, compOn, masterOn, limiterOn);
				int peak = PeakLevel(pumpBlock);
				outStream.Write(pumpBlock, null);
				lastOutputTimestamp = Stopwatch.GetTimestamp();

				if (peak <= TailQuietPeak)
					tailQuietCount++;
				else
					tailQuietCount = 0;
				tailBlockCount++;

				// Pitch holds a fixed queue latency (~4096 samples), so give the tail pump
				// enough quiet blocks to let that buffered audio surface before stopping.
				int quietLimit = reverbOn ? TailQuietBlocks : (pitchOn ? 12 : 4);
				if (tailQuietCount >= quietLimit || tailBlockCount >= TailMaxBlocks)
				{
					tailPending = false;
					ResetStates();
				}
				return true;
			}
		}

		private static int PeakLevel(byte[] pcm)
		{
			var shorts = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
			int peak = 0;
			for (int i = 0; i < shorts.Length; i++)
			{
				int v = shorts[i];
				if (v < 0) v = -v;
				if (v > peak) peak = v;
			}
			return peak;
		}

		private void ProcessFrames(Span<byte> fullBytes, bool eqOn, bool reverbOn, bool pitchOn, bool distOn,
			bool compOn, bool masterOn, bool limiterOn)
		{
			int sampleCount = fullBytes.Length / sizeof(short);
			if (sampleCount <= 0)
				return;
			if (work.Length < sampleCount)
				work = new float[sampleCount];

			var shorts = MemoryMarshal.Cast<byte, short>(fullBytes);
			for (int i = 0; i < sampleCount; i++)
				work[i] = shorts[i] * (1f / 32768f);

			if (eqOn)
				ProcessEq(work, sampleCount);
			if (pitchOn)
				pitch.Process(work, sampleCount, p.Pitch);
			if (reverbOn)
				reverb.Process(work, sampleCount, p.Reverb);
			if (distOn)
				distortion.Process(work, sampleCount, p.Distortion);
			if (compOn)
				compressor.Process(work, sampleCount, p.Compressor);
			if (masterOn)
			{
				float gain = DbToLinear(p.Master.Gain);
				for (int i = 0; i < sampleCount; i++)
					work[i] *= gain;
			}
			if (limiterOn)
				limiter.Process(work, sampleCount, p.Limiter);

			for (int i = 0; i < sampleCount; i++)
			{
				int v = (int)Math.Round(work[i] * 32768f);
				if (v < short.MinValue) v = short.MinValue;
				else if (v > short.MaxValue) v = short.MaxValue;
				shorts[i] = (short)v;
			}
		}

		private void ResetStates()
		{
			Array.Clear(eqState, 0, eqState.Length);
			pitch.Clear();
			reverb.Clear();
			distortion.Clear();
			compressor.Clear();
			limiter.Clear();
			tailQuietCount = 0;
			tailBlockCount = 0;
		}

		private static float DbToLinear(float db)
			=> (float)Math.Pow(10.0, db / 20.0);

		// EQ ------------------------------------------------------------------

		private struct BiquadCoeffs
		{
			public double B0, B1, B2, A1, A2;
		}

		private struct BiquadState
		{
			public double S1, S2;
		}

		private void UpdateEqCoefficients()
		{
			var eq = p.Eq;
			for (int i = 0; i < FxCatalog.BandCount; i++)
			{
				var band = eq.Bands[i];
				ComputeBiquad(band.Type, band.Freq, band.Gain, band.Q, out eqCoeff[i]);
			}
		}

		private static void ComputeBiquad(int type, float freq, float gainDb, float q, out BiquadCoeffs c)
		{
			double f = Clamp(freq, 20f, 20000f);
			double gain = Clamp(gainDb, -24f, 24f);
			double qq = Clamp(q, 0.1f, 10f);
			double w0 = 2.0 * Math.PI * f / SampleRate;
			double cos = Math.Cos(w0);
			double sin = Math.Sin(w0);

			double b0, b1, b2, a0, a1, a2;
			switch (type)
			{
			case 1: // lowshelf
			case 2: // highshelf
			{
				double A = Math.Pow(10.0, gain / 40.0);
				double alpha = sin / 2.0 * Math.Sqrt(2.0); // S = 1
				double sqrtA = Math.Sqrt(A);
				double twoSqrtAlpha = 2.0 * sqrtA * alpha;
				if (type == 1)
				{
					b0 = A * ((A + 1) - (A - 1) * cos + twoSqrtAlpha);
					b1 = 2 * A * ((A - 1) - (A + 1) * cos);
					b2 = A * ((A + 1) - (A - 1) * cos - twoSqrtAlpha);
					a0 = (A + 1) + (A - 1) * cos + twoSqrtAlpha;
					a1 = -2 * ((A - 1) + (A + 1) * cos);
					a2 = (A + 1) + (A - 1) * cos - twoSqrtAlpha;
				}
				else
				{
					b0 = A * ((A + 1) + (A - 1) * cos + twoSqrtAlpha);
					b1 = -2 * A * ((A - 1) + (A + 1) * cos);
					b2 = A * ((A + 1) + (A - 1) * cos - twoSqrtAlpha);
					a0 = (A + 1) - (A - 1) * cos + twoSqrtAlpha;
					a1 = 2 * ((A - 1) - (A + 1) * cos);
					a2 = (A + 1) - (A - 1) * cos - twoSqrtAlpha;
				}
				break;
			}
			default:
			{
				double alpha = sin / (2.0 * qq);
				if (type == 3) // lowpass
				{
					b0 = (1 - cos) / 2;
					b1 = 1 - cos;
					b2 = (1 - cos) / 2;
				}
				else if (type == 4) // highpass
				{
					b0 = (1 + cos) / 2;
					b1 = -(1 + cos);
					b2 = (1 + cos) / 2;
				}
				else // peak (0)
				{
					double A = Math.Pow(10.0, gain / 40.0);
					b0 = 1 + alpha * A;
					b1 = -2 * cos;
					b2 = 1 - alpha * A;
					a0 = 1 + alpha / A;
					a1 = -2 * cos;
					a2 = 1 - alpha / A;
					goto Normalize;
				}
				a0 = 1 + alpha;
				a1 = -2 * cos;
				a2 = 1 - alpha;
				break;
			}
			}
		Normalize:
			if (Math.Abs(a0) < 1e-12)
				a0 = 1e-12;
			c = new BiquadCoeffs
			{
				B0 = b0 / a0,
				B1 = b1 / a0,
				B2 = b2 / a0,
				A1 = a1 / a0,
				A2 = a2 / a0,
			};
		}

		private void ProcessEq(float[] buf, int samples)
		{
			int frames = samples / Channels;
			for (int band = 0; band < FxCatalog.BandCount; band++)
			{
				var c = eqCoeff[band];
				int stateBase = band * Channels;
				for (int frame = 0; frame < frames; frame++)
				{
					int idx = frame * Channels;
					for (int ch = 0; ch < Channels; ch++)
					{
						ref var st = ref eqState[stateBase + ch];
						double x = buf[idx + ch];
						double y = c.B0 * x + st.S1;
						st.S1 = c.B1 * x - c.A1 * y + st.S2;
						st.S2 = c.B2 * x - c.A2 * y;
						buf[idx + ch] = (float)y;
					}
				}
			}
		}

		private static float Clamp(float value, float min, float max)
		{
			if (value < min) return min;
			if (value > max) return max;
			return value;
		}

		private static float Clamp01(float value)
		{
			if (value < 0f) return 0f;
			if (value > 1f) return 1f;
			return value;
		}

		// Reverb (Freeverb-ish) ------------------------------------------------

		private sealed class ReverbDsp
		{
			private const int CombCount = 8;
			private const int AllpassCount = 4;
			private const float FixedGain = 0.015f;
			private static readonly int[] CombTuning = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
			private static readonly int[] AllpassTuning = { 556, 441, 341, 225 };
			private const int StereoSpread = 23;

			private readonly CombFilter[][] combs = new CombFilter[2][];
			private readonly AllpassFilter[][] allpasses = new AllpassFilter[2][];
			private readonly float[] preBuffer = new float[SampleRate * 200 / 1000 + 1];
			private int preWrite;

			public ReverbDsp()
			{
				for (int ch = 0; ch < 2; ch++)
				{
					combs[ch] = new CombFilter[CombCount];
					for (int i = 0; i < CombCount; i++)
					{
						int len = ScaleTuning(CombTuning[i] + (ch == 1 ? StereoSpread : 0));
						combs[ch][i] = new CombFilter(len);
					}
					allpasses[ch] = new AllpassFilter[AllpassCount];
					for (int i = 0; i < AllpassCount; i++)
					{
						int len = ScaleTuning(AllpassTuning[i] + (ch == 1 ? StereoSpread : 0));
						allpasses[ch][i] = new AllpassFilter(len);
					}
				}
			}

			private static int ScaleTuning(int tuning44)
				=> Math.Max(1, (int)Math.Round(tuning44 * (double)SampleRate / 44100.0));

			public void Clear()
			{
				for (int ch = 0; ch < 2; ch++)
				{
					for (int i = 0; i < CombCount; i++)
						combs[ch][i].Clear();
					for (int i = 0; i < AllpassCount; i++)
						allpasses[ch][i].Clear();
				}
				Array.Clear(preBuffer, 0, preBuffer.Length);
				preWrite = 0;
			}

			public void Process(float[] buf, int samples, ReverbParams rp)
			{
				int frames = samples / 2;
				float mix = Clamp01(rp.Mix);
				float wetGain = Clamp(rp.Wet, 0f, 2f);
				float width = Clamp01(rp.Width);
				float feedback = Clamp(0.55f + Clamp01(rp.RoomSize) * 0.42f, 0f, 0.97f);
				float damp1 = Clamp01(rp.Damp) * 0.4f;
				float damp2 = 1f - damp1;
				float preDelayMs = Clamp(rp.PreDelay, 0f, 200f);
				int preDelaySamples = (int)Math.Round(preDelayMs * SampleRate / 1000.0);
				if (preDelaySamples >= preBuffer.Length)
					preDelaySamples = preBuffer.Length - 1;

				float width1 = width * 0.5f + 0.5f;
				float width2 = (1f - width) * 0.5f;
				float dryGain = 1f - mix;
				float wetMix = mix * wetGain;

				for (int frame = 0; frame < frames; frame++)
				{
					int idx = frame * 2;
					float inL = buf[idx];
					float inR = buf[idx + 1];
					float mono = (inL + inR) * 0.5f;

					float pre;
					if (preDelaySamples == 0)
					{
						pre = mono;
					}
					else
					{
						int read = preWrite - preDelaySamples;
						if (read < 0)
							read += preBuffer.Length;
						pre = preBuffer[read];
					}
					preBuffer[preWrite] = mono;
					if (++preWrite >= preBuffer.Length)
						preWrite = 0;

					float input = pre * FixedGain;
					float outL = 0f;
					float outR = 0f;
					for (int i = 0; i < CombCount; i++)
					{
						outL += combs[0][i].Process(input, feedback, damp1, damp2);
						outR += combs[1][i].Process(input, feedback, damp1, damp2);
					}
					for (int i = 0; i < AllpassCount; i++)
					{
						outL = allpasses[0][i].Process(outL);
						outR = allpasses[1][i].Process(outR);
					}

					float wetL = (outL * width1 + outR * width2) * wetMix;
					float wetR = (outR * width1 + outL * width2) * wetMix;
					buf[idx] = inL * dryGain + wetL;
					buf[idx + 1] = inR * dryGain + wetR;
				}
			}

			private sealed class CombFilter
			{
				private readonly float[] buffer;
				private int index;
				private float filterStore;

				public CombFilter(int length)
				{
					buffer = new float[Math.Max(1, length)];
				}

				public float Process(float input, float feedback, float damp1, float damp2)
				{
					float output = buffer[index];
					filterStore = output * damp2 + filterStore * damp1;
					buffer[index] = input + filterStore * feedback;
					if (++index >= buffer.Length)
						index = 0;
					return output;
				}

				public void Clear()
				{
					Array.Clear(buffer, 0, buffer.Length);
					index = 0;
					filterStore = 0f;
				}
			}

			private sealed class AllpassFilter
			{
				private readonly float[] buffer;
				private int index;

				public AllpassFilter(int length)
				{
					buffer = new float[Math.Max(1, length)];
				}

				public float Process(float input)
				{
					float bufout = buffer[index];
					float output = -input + bufout;
					buffer[index] = input + bufout * 0.5f;
					if (++index >= buffer.Length)
						index = 0;
					return output;
				}

				public void Clear()
				{
					Array.Clear(buffer, 0, buffer.Length);
					index = 0;
				}
			}
		}

		// Distortion -----------------------------------------------------------

		private sealed class DistortionDsp
		{
			private float lpL;
			private float lpR;

			public void Clear()
			{
				lpL = 0f;
				lpR = 0f;
			}

			public void Process(float[] buf, int samples, DistortionParams dp)
			{
				int frames = samples / 2;
				int mode = dp.Mode;
				if (mode < 0 || mode >= FxCatalog.DistortionModeOptions.Length)
					mode = 0;
				float drive = DbToLinear(Clamp(dp.Drive, 0f, 36f));
				float outGain = DbToLinear(Clamp(dp.Output, -24f, 24f));
				float mix = Clamp01(dp.Mix);
				double toneHz = Clamp(dp.Tone, 200f, 20000f);
				float toneCoef = (float)(1.0 - Math.Exp(-2.0 * Math.PI * toneHz / SampleRate));

				for (int frame = 0; frame < frames; frame++)
				{
					int idx = frame * 2;
					float dryL = buf[idx];
					float dryR = buf[idx + 1];

					float wetL = Shape(dryL * drive, mode);
					float wetR = Shape(dryR * drive, mode);

					lpL += toneCoef * (wetL - lpL);
					lpR += toneCoef * (wetR - lpR);
					wetL = lpL * outGain;
					wetR = lpR * outGain;

					buf[idx] = dryL + (wetL - dryL) * mix;
					buf[idx + 1] = dryR + (wetR - dryR) * mix;
				}
			}

			private static float Shape(float x, int mode)
			{
				switch (mode)
				{
				case 1: // hard
					if (x > 1f) return 1f;
					if (x < -1f) return -1f;
					return x;
				case 2: // fold
				{
					double y = (x + 1.0) % 4.0;
					if (y < 0.0) y += 4.0;
					if (y > 2.0) y = 4.0 - y;
					return (float)(y - 1.0);
				}
				default: // soft tanh
					return (float)Math.Tanh(x);
				}
			}
		}

		// Compressor -----------------------------------------------------------

		private sealed class CompressorDsp
		{
			private double envDb; // <= 0 gain reduction in dB

			public void Clear() => envDb = 0.0;

			public void Process(float[] buf, int samples, CompressorParams cp)
			{
				int frames = samples / 2;
				double threshold = Clamp(cp.Threshold, -60f, 0f);
				double ratio = Clamp(cp.Ratio, 1f, 20f);
				double attackMs = Clamp(cp.Attack, 0.1f, 200f);
				double releaseMs = Clamp(cp.Release, 10f, 2000f);
				double knee = Clamp(cp.Knee, 0f, 24f);
				double makeup = Clamp(cp.Makeup, -12f, 24f);
				float mix = Clamp01(cp.Mix);
				double slope = 1.0 / ratio - 1.0;
				double attackCoef = Math.Exp(-1.0 / (attackMs * 0.001 * SampleRate));
				double releaseCoef = Math.Exp(-1.0 / (releaseMs * 0.001 * SampleRate));
				const double DbToLin = 0.11512925464970229; // ln(10) / 20

				for (int frame = 0; frame < frames; frame++)
				{
					int idx = frame * 2;
					float dryL = buf[idx];
					float dryR = buf[idx + 1];
					double peak = Math.Max(Math.Abs(dryL), Math.Abs(dryR));
					if (peak < 1e-6) peak = 1e-6;
					double xDb = 20.0 * Math.Log10(peak);

					double gr = 0.0;
					double over = xDb - threshold;
					if (over <= -knee * 0.5)
					{
						gr = 0.0;
					}
					else if (knee > 0.0 && over < knee * 0.5)
					{
						double t = over + knee * 0.5;
						gr = slope * t * t / (2.0 * knee);
					}
					else
					{
						gr = slope * over;
					}

					if (gr < envDb)
						envDb = attackCoef * envDb + (1.0 - attackCoef) * gr;
					else
						envDb = releaseCoef * envDb + (1.0 - releaseCoef) * gr;

					float gain = (float)Math.Exp((envDb + makeup) * DbToLin);
					float wetL = dryL * gain;
					float wetR = dryR * gain;
					buf[idx] = dryL + (wetL - dryL) * mix;
					buf[idx + 1] = dryR + (wetR - dryR) * mix;
				}
			}
		}

		// Limiter --------------------------------------------------------------

		private sealed class LimiterDsp
		{
			private double currentGain = 1.0;

			public void Clear() => currentGain = 1.0;

			public void Process(float[] buf, int samples, LimiterParams lp)
			{
				int frames = samples / 2;
				double ceilingDb = Clamp(lp.Ceiling, -24f, 0f);
				double ceiling = Math.Pow(10.0, ceilingDb / 20.0);
				double releaseMs = Clamp(lp.Release, 1f, 1000f);
				double releaseCoef = Math.Exp(-1.0 / (releaseMs * 0.001 * SampleRate));

				for (int frame = 0; frame < frames; frame++)
				{
					int idx = frame * 2;
					float l = buf[idx];
					float r = buf[idx + 1];
					double peak = Math.Max(Math.Abs(l), Math.Abs(r));
					double required = peak > ceiling ? ceiling / peak : 1.0;

					if (required < currentGain)
						currentGain = required;
					else
						currentGain += (1.0 - currentGain) * (1.0 - releaseCoef);
					if (currentGain > 1.0) currentGain = 1.0;

					double gl = l * currentGain;
					double gr = r * currentGain;
					if (gl > ceiling) gl = ceiling;
					else if (gl < -ceiling) gl = -ceiling;
					if (gr > ceiling) gr = ceiling;
					else if (gr < -ceiling) gr = -ceiling;
					buf[idx] = (float)gl;
					buf[idx + 1] = (float)gr;
				}
			}
		}

		// Pitch (phase vocoder) ------------------------------------------------

		/// <summary>
		/// 相位声码器变调：FFT 2048 / hop 512（75% 重叠 Hann 窗），左右声道独立跟踪
		/// 相位。只改变相位推进速率（频率乘以 2^(semitones/12)），因此保持时长。
		/// 固定输出延迟由输出队列预填一个 FFT 长度保证，输入输出始终等长。
		/// </summary>
		private sealed class PitchDsp
		{
			private const int FftSize = 2048;
			private const int HopSize = FftSize / 4;
			private const int Bins = FftSize / 2 + 1;
			private const int MaxChunk = 1024;
			private const int QueueCapacity = 8192;
			private const double TwoPi = Math.PI * 2.0;
			private const float OlaNormalize = 1f / 1.5f;

			private static readonly float[] Window = BuildWindow();
			private static readonly double[] TwinCos = BuildTwinCos();
			private static readonly double[] TwinSin = BuildTwinSin();
			private static readonly int[] BitRev = BuildBitReverse();

			private readonly ChannelState left = new ChannelState();
			private readonly ChannelState right = new ChannelState();

			public void Clear()
			{
				left.Clear();
				right.Clear();
			}

			public void Process(float[] interleaved, int samples, PitchParams pp)
			{
				int frames = samples / 2;
				if (frames <= 0)
					return;
				double semitones = Clamp(pp.Semitones, -12f, 12f);
				double ratio = Math.Pow(2.0, semitones / 12.0);
				int offset = 0;
				while (offset < frames)
				{
					int chunk = Math.Min(MaxChunk, frames - offset);
					left.Process(interleaved, offset, 0, chunk, ratio);
					right.Process(interleaved, offset, 1, chunk, ratio);
					offset += chunk;
				}
			}

			private static float[] BuildWindow()
			{
				var w = new float[FftSize];
				for (int i = 0; i < FftSize; i++)
					w[i] = (float)(0.5 - 0.5 * Math.Cos(TwoPi * i / FftSize));
				return w;
			}

			private static double[] BuildTwinCos()
			{
				var t = new double[FftSize];
				for (int i = 0; i < FftSize; i++)
					t[i] = Math.Cos(TwoPi * i / FftSize);
				return t;
			}

			private static double[] BuildTwinSin()
			{
				var t = new double[FftSize];
				for (int i = 0; i < FftSize; i++)
					t[i] = Math.Sin(TwoPi * i / FftSize);
				return t;
			}

			private static int[] BuildBitReverse()
			{
				int bits = 0;
				while ((1 << bits) < FftSize) bits++;
				var rev = new int[FftSize];
				for (int i = 0; i < FftSize; i++)
				{
					int x = i, r = 0;
					for (int b = 0; b < bits; b++)
					{
						r = (r << 1) | (x & 1);
						x >>= 1;
					}
					rev[i] = r;
				}
				return rev;
			}

			private static void Fft(double[] re, double[] im, bool inverse)
			{
				int n = FftSize;
				for (int i = 0; i < n; i++)
				{
					int j = BitRev[i];
					if (j > i)
					{
						double t = re[i]; re[i] = re[j]; re[j] = t;
						t = im[i]; im[i] = im[j]; im[j] = t;
					}
				}
				for (int len = 2; len <= n; len <<= 1)
				{
					int half = len >> 1;
					int step = n / len;
					for (int start = 0; start < n; start += len)
					{
						for (int j = 0; j < half; j++)
						{
							int tw = j * step;
							double wr = TwinCos[tw];
							double wi = TwinSin[tw];
							if (!inverse)
								wi = -wi;
							int a = start + j;
							int b = a + half;
							double tr = re[b] * wr - im[b] * wi;
							double ti = re[b] * wi + im[b] * wr;
							re[b] = re[a] - tr;
							im[b] = im[a] - ti;
							re[a] += tr;
							im[a] += ti;
						}
					}
				}
				if (inverse)
				{
					double inv = 1.0 / n;
					for (int i = 0; i < n; i++)
					{
						re[i] *= inv;
						im[i] *= inv;
					}
				}
			}

			private sealed class ChannelState
			{
				private const int InCapacity = 8192;
				private const int OutCapacity = 32768;
				private const int PrefillSamples = 4096;

				private readonly float[] inBuf = new float[InCapacity];
				private int inCount;
				double anaPos;

				private readonly float[] outQ = new float[OutCapacity];
				private int qCount = PrefillSamples;
				double readPos;

				private readonly double[] re = new double[FftSize];
				private readonly double[] im = new double[FftSize];
				private readonly float[] ola = new float[FftSize];
				private readonly double[] lastPhase = new double[Bins];
				private readonly double[] sumPhase = new double[Bins];
				private bool started;

				public void Clear()
				{
					inCount = 0;
					anaPos = 0.0;
					qCount = PrefillSamples;
					readPos = 0.0;
					Array.Clear(inBuf, 0, inBuf.Length);
					Array.Clear(outQ, 0, outQ.Length);
					Array.Clear(ola, 0, ola.Length);
					Array.Clear(lastPhase, 0, lastPhase.Length);
					Array.Clear(sumPhase, 0, sumPhase.Length);
					started = false;
				}

				/// <summary>
				/// 两级变调：先相位声码器按 ratio 做时间伸缩（输出长度 × ratio，
				/// 音高不变），再按 ratio 重采样恢复原时长并把音高 × ratio。
				/// 输出严格与输入等长；启动和尾部的固定延迟由调用方排空。
				/// </summary>
				public void Process(float[] interleaved, int frameOffset, int channel, int frames, double ratio)
				{
					if (frames <= 0)
						return;

					// 1) 输入进入历史缓冲。
					if (inCount + frames > InCapacity)
						CompactInput(0);
					for (int i = 0; i < frames; i++)
						inBuf[inCount + i] = interleaved[(frameOffset + i) * 2 + channel];
					inCount += frames;

					// 2) 时间伸缩阶段：分析跳步 Ha = Hs / ratio，合成跳步固定 HopSize。
					double ha = HopSize / ratio;
					while (anaPos + FftSize + 2 <= inCount)
					{
						ProcessFrame(ha, ratio);
						anaPos += ha;
					}

					int dropIn = (int)anaPos;
					if (dropIn > 0)
					{
						Array.Copy(inBuf, dropIn, inBuf, 0, inCount - dropIn);
						inCount -= dropIn;
						anaPos -= dropIn;
					}

					// 3) 重采样阶段：以 ratio 为步长读取伸缩后的流并线性插值。
					for (int i = 0; i < frames; i++)
					{
						int idx = (int)readPos;
						if (idx + 1 < qCount)
						{
							double frac = readPos - idx;
							float a = outQ[idx];
							float b = outQ[idx + 1];
							interleaved[(frameOffset + i) * 2 + channel] = (float)(a + (b - a) * frac);
							readPos += ratio;
						}
						else
						{
							// 缓冲尚未攒够：输出静音但保持读指针，宁可固定延迟也不丢样本。
							interleaved[(frameOffset + i) * 2 + channel] = 0f;
						}
					}

					int dropOut = (int)readPos;
					if (dropOut > qCount)
						dropOut = qCount;
					if (dropOut > 0)
					{
						if (dropOut < qCount)
							Array.Copy(outQ, dropOut, outQ, 0, qCount - dropOut);
						qCount -= dropOut;
						readPos -= dropOut;
					}
				}

				private void CompactInput(int keepFrom)
				{
					if (keepFrom > 0)
					{
						Array.Copy(inBuf, keepFrom, inBuf, 0, inCount - keepFrom);
						inCount -= keepFrom;
						anaPos -= keepFrom;
					}
				}

				private void ProcessFrame(double analysisHop, double stretch)
				{
					int i0 = (int)anaPos;
					double frac = anaPos - i0;
					double oneMinus = 1.0 - frac;
					for (int i = 0; i < FftSize; i++)
					{
						double sample = inBuf[i0 + i] * oneMinus + inBuf[i0 + i + 1] * frac;
						re[i] = sample * Window[i];
						im[i] = 0.0;
					}
					Fft(re, im, false);

					double dcRe = re[0];
					double nyquistRe = re[FftSize / 2];
					bool first = !started;
					started = true;

					for (int k = 1; k < FftSize / 2; k++)
					{
						double mag = Math.Sqrt(re[k] * re[k] + im[k] * im[k]);
						double phase = Math.Atan2(im[k], re[k]);
						double expected = TwoPi * analysisHop * k / FftSize;
						double delta = (phase - lastPhase[k] - expected) % TwoPi;
						if (delta > Math.PI) delta -= TwoPi;
						else if (delta < -Math.PI) delta += TwoPi;
						lastPhase[k] = phase;

						double sum;
						if (first)
						{
							sum = phase;
						}
						else
						{
							sum = (sumPhase[k] + (expected + delta) * stretch) % TwoPi;
							if (sum > Math.PI) sum -= TwoPi;
							else if (sum < -Math.PI) sum += TwoPi;
						}
						sumPhase[k] = sum;

						re[k] = mag * Math.Cos(sum);
						im[k] = mag * Math.Sin(sum);
					}

					re[0] = dcRe;
					im[0] = 0.0;
					re[FftSize / 2] = nyquistRe;
					im[FftSize / 2] = 0.0;
					for (int k = 1; k < FftSize / 2; k++)
					{
						re[FftSize - k] = re[k];
						im[FftSize - k] = -im[k];
					}

					Fft(re, im, true);

					for (int i = 0; i < FftSize; i++)
						ola[i] += (float)re[i] * Window[i] * OlaNormalize;

					if (qCount + HopSize > OutCapacity)
					{
						int drop = (int)readPos;
						if (drop > 0)
						{
							Array.Copy(outQ, drop, outQ, 0, qCount - drop);
							qCount -= drop;
							readPos -= drop;
						}
					}
					if (qCount + HopSize <= OutCapacity)
					{
						Array.Copy(ola, 0, outQ, qCount, HopSize);
						qCount += HopSize;
					}

					Array.Copy(ola, HopSize, ola, 0, FftSize - HopSize);
					Array.Clear(ola, FftSize - HopSize, HopSize);
				}
			}
		}
	}
}
