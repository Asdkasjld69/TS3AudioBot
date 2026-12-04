// Adaptive Volume Equalizer plugin for TS3AudioBot
//
// A single-band loudness normalizer (AGC) whose *constraint* and *control*
// parameters adapt slowly to the material, while the loudness *target*
// (the normalization invariant) stays fixed.
//
// Design rules (see README.md):
//  - `target` is a specification, not a tunable: it never adapts. If it did,
//    the reference would depend on the input and the system would no longer be
//    a normalizer (and could self-oscillate).
//  - `maxgain` and the time constants are constraint/control parameters: they
//    may adapt, because they only change *how* the target is approached.
//  - All adaptation is slow (seconds) and rate-limited with hysteresis, so it
//    can never turn the normalizer into a compressor.
//  - Per-track statistics are reset on every track start.

using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NLog;
using TS3AudioBot.Audio;
using TS3AudioBot.CommandSystem;
using TS3AudioBot.Config;
using TS3AudioBot.Plugins;
using TSLib.Audio;
using TSLib.Helper;

namespace AdaptiveVolumeEqualizer
{
	public sealed class AdaptiveVolumeEqualizerPlugin : IBotPlugin
	{
		private static readonly Logger Log = LogManager.GetCurrentClassLogger();
		private const string SettingsFileName = "AdaptiveVolumeEqualizer.settings.json";

		private readonly Player player;
		private readonly PlayManager playManager;
		private readonly EqualizerSettings settings;
		private readonly AdaptiveEqualizerPipe pipe;
		private readonly string settingsFile;

		private IAudioPassiveConsumer? restoreDownstream;
		private bool initialized;
		private Timer? upstreamGainSampler;

		public AdaptiveVolumeEqualizerPlugin(Player player, PlayManager playManager, ConfRoot confRoot)
		{
			this.player = player ?? throw new ArgumentNullException(nameof(player));
			this.playManager = playManager ?? throw new ArgumentNullException(nameof(playManager));
			settings = new EqualizerSettings();
			pipe = new AdaptiveEqualizerPipe(settings);
			settingsFile = ResolveSettingsFile(confRoot);
		}

		public void Initialize()
		{
			if (initialized)
				return;
			initialized = true;

			// Restore the last persisted knobs before the pipe starts running.
			LoadSettings();
			// Start conservative: the ceiling is decided from the track's own level on
			// the next track start (Process reset). A track already playing when the
			// plugin reloads keeps this safe bound instead of a 15 dB boost.
			pipe.SeedEffectiveMaxGain(Math.Min(settings.MaxGainDb, settings.MinAdaptiveMaxGainDb));

			// Insert between the stall check and the encoder. Music volume now lives on
			// the source (MusicVolumeProducer), so this pipe runs *after* it: the target
			// is shifted by the user volume (sampled below) so normalizing can no
			// longer cancel `!volume` or the announcement duck.
			var upstream = player.StallCheckPipe;
			restoreDownstream = upstream.OutStream;
			pipe.OutStream = restoreDownstream;
			upstream.OutStream = pipe;

			playManager.BeforeResourceStarted += OnBeforeResourceStarted;

			// The pipe sits after MusicVolumeProducer, so it has to know the user
			// volume (and whether an announcement is ducking the music). Sampling from
			// a timer keeps the Player gain lock off the audio thread.
			upstreamGainSampler = new Timer(_ => SampleUpstreamGain(), null, 0, 500);
		}

		public void Dispose()
		{
			if (!initialized)
				return;
			initialized = false;

			upstreamGainSampler?.Dispose();
			upstreamGainSampler = null;

			playManager.BeforeResourceStarted -= OnBeforeResourceStarted;

			var upstream = player.StallCheckPipe;
			if (ReferenceEquals(upstream.OutStream, pipe))
				upstream.OutStream = restoreDownstream;
		}

		private Task OnBeforeResourceStarted(object? sender, PlayInfoEventArgs e)
		{
			// Every track starts with clean adaptive statistics.
			pipe.RequestReset();
			return Task.CompletedTask;
		}

		/// <summary>Feeds the pipe the upstream gains it must not normalize away.</summary>
		private void SampleUpstreamGain()
		{
			try
			{
				pipe.UserVolumeFactor = AudioValues.HumanVolumeToFactor(player.Volume);
				// Hold while an announcement ducks the music *and* while the music is
				// fading back up: MusicDuckFactor is already 1 the instant the fade
				// starts, so checking it alone would let the AGC chase the rising ramp.
				pipe.HoldGain = player.MusicDuckFactor < 0.999f || player.MusicVolume.IsRamping;
			}
			catch
			{
				// A fault in the sampler must never take down playback.
			}
		}

		// ---------------------------------------------------------------- commands

		[Command("equalizer")]
		public string CommandStatus()
		{
			var sb = new StringBuilder();
			sb.Append("Equalizer ").Append(settings.Enabled ? "on" : "off");
			sb.Append(", adaptive ").Append(settings.Adaptive ? "on" : "off");
			sb.Append(", target ").Append(Db(settings.TargetDb)).Append(" dBFS");
			sb.Append(", maxgain ").Append(Db(settings.MaxGainDb)).Append(" dB");
			if (settings.Adaptive)
				sb.Append(" (effective ").Append(Db(pipe.EffectiveMaxGainDb)).Append(" dB)");
			sb.Append(", current gain ").Append(Db(pipe.ReportedGainDb, true)).Append(" dB");
			return sb.ToString();
		}

		[Command("equalizer on")]
		public string CommandOn()
		{
			settings.Enabled = true;
			SaveSettings();
			return "Equalizer on.";
		}

		[Command("equalizer off")]
		public string CommandOff()
		{
			settings.Enabled = false;
			SaveSettings();
			return "Equalizer off.";
		}

		[Command("equalizer toggle")]
		public string CommandToggle()
		{
			settings.Enabled = !settings.Enabled;
			SaveSettings();
			return "Equalizer " + (settings.Enabled ? "on." : "off.");
		}

		[Command("equalizer target")]
		public string CommandTarget(string value)
		{
			var db = ParseDb(value, "target");
			if (db < -30f || db > 0f)
				throw new CommandException("Target loudness must be between -30 and 0 dBFS.", CommandExceptionReason.CommandError);
			settings.TargetDb = db;
			SaveSettings();
			return "Target loudness set to " + Db(db) + " dBFS.";
		}

		[Command("equalizer maxgain")]
		public string CommandMaxGain(string value)
		{
			var db = ParseDb(value, "maxgain");
			if (db < 3f || db > 30f)
				throw new CommandException("Max gain must be between 3 and 30 dB.", CommandExceptionReason.CommandError);
			settings.MaxGainDb = db;
			// Reflect the new limit right away; the loudness controller only runs on
			// audio blocks, so without this the displayed/applied bound would lag
			// until the next song produces samples.
			pipe.SeedEffectiveMaxGain(db);
			SaveSettings();
			return "Max gain set to " + Db(db) + " dB.";
		}

		[Command("equalizer adaptive")]
		public string CommandAdaptive(string value)
		{
			switch (value.Trim().ToLowerInvariant())
			{
			case "on":
				settings.Adaptive = true;
				SaveSettings();
				return "Adaptive parameters on.";
			case "off":
				settings.Adaptive = false;
				SaveSettings();
				return "Adaptive parameters off.";
			case "toggle":
				settings.Adaptive = !settings.Adaptive;
				SaveSettings();
				return "Adaptive parameters " + (settings.Adaptive ? "on." : "off.");
			default:
				throw new CommandException("Expected 'on' or 'off'.", CommandExceptionReason.CommandError);
			}
		}

		[Command("equalizer reset")]
		public string CommandReset()
		{
			pipe.RequestReset();
			return "Adaptive statistics reset.";
		}

		private static float ParseDb(string value, string name)
		{
			if (!float.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var db))
				throw new CommandException("Could not parse " + name + " value.", CommandExceptionReason.CommandError);
			return db;
		}

		private static string Db(float value, bool signed = false)
			=> value.ToString(signed ? "+0.#;-0.#;0" : "0.#", CultureInfo.InvariantCulture);

		// ------------------------------------------------------------- persistence

		// The settings live next to the plugin so they travel with the deployment.
		// Relative paths in the config are resolved against the process working
		// directory, which is how the plugin loader itself resolves the folder.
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

				var loaded = JsonConvert.DeserializeObject<EqualizerSettingsFile>(File.ReadAllText(settingsFile));
				if (loaded is null)
					return;

				settings.TargetDb = ClampDb(loaded.TargetDb, -30f, 0f);
				settings.MaxGainDb = ClampDb(loaded.MaxGainDb, 3f, 30f);
				settings.Adaptive = loaded.Adaptive;
				settings.Enabled = loaded.Enabled;
				Log.Info("Loaded equalizer settings from {0}", settingsFile);
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "Could not load equalizer settings from {0}, keeping defaults.", settingsFile);
			}
		}

		private void SaveSettings()
		{
			try
			{
				var data = new EqualizerSettingsFile
				{
					Enabled = settings.Enabled,
					Adaptive = settings.Adaptive,
					TargetDb = settings.TargetDb,
					MaxGainDb = settings.MaxGainDb,
				};

				var dir = Path.GetDirectoryName(settingsFile);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);

				// Write then swap so a crash mid-write cannot leave a truncated file.
				var tmp = settingsFile + ".tmp";
				File.WriteAllText(tmp, JsonConvert.SerializeObject(data, Formatting.Indented));
				if (File.Exists(settingsFile))
					File.Replace(tmp, settingsFile, null);
				else
					File.Move(tmp, settingsFile);
			}
			catch (Exception ex)
			{
				Log.Warn(ex, "Could not save equalizer settings to {0}.", settingsFile);
			}
		}

		private static float ClampDb(float value, float lo, float hi)
			=> value < lo ? lo : (value > hi ? hi : value);
	}

	/// <summary>On-disk form of the user-facing knobs. Missing fields keep their defaults.</summary>
	internal sealed class EqualizerSettingsFile
	{
		public bool Enabled { get; set; } = true;
		public bool Adaptive { get; set; } = true;
		public float TargetDb { get; set; } = -16f;
		public float MaxGainDb { get; set; } = 15f;
	}

	/// <summary>Parameters shared between the command thread and the audio thread.</summary>
	internal sealed class EqualizerSettings
	{
		// Specification: never adapted.
		public volatile float TargetDb = -16f;

		// User-facing knobs.
		public volatile bool Enabled = true;
		public volatile bool Adaptive = true;
		public volatile float MaxGainDb = 15f;

		// Safety bounds for the adaptive controller.
		// MinAdaptiveMaxGainDb is the conservative ceiling used right after a plugin reload
		// (see Initialize) until the next track start locks its own. It is deliberately not
		// a lower bound of the locked ceiling: a track that needs no boost must get none.
		public volatile float MinAdaptiveMaxGainDb = 3f;
		public volatile float MaxCutDb = 20f;
		public volatile float NoiseCeilingDb = -55f;

		// Noise gate on the measured input level.
		public volatile float GateDb = -70f;

		// Control-law time constants (seconds).
		public volatile float RmsAttack = 0.05f;
		public volatile float RmsRelease = 0.6f;
		public volatile float GainAttack = 0.08f;
		public volatile float GainRelease = 2.0f;

		/// <summary>Set to 1 to ask the audio thread to reset its adaptive state.</summary>
		public int ResetRequested;

		// Upstream gain the pipe sits behind: MusicVolumeProducer (user volume) and,
		// during announcements, its duck factor. See AdaptiveEqualizerPipe.Process.
		public volatile float UserVolumeFactor = 1f;
		public volatile bool HoldGain;
	}

	/// <summary>
	/// Single-band RMS loudness normalizer with slow parameter adaptation.
	/// Runs on the audio thread; only the reported values are shared outward.
	/// </summary>
	internal sealed class AdaptiveEqualizerPipe : IAudioPipe
	{
		private const int SampleRate = 48000;
		private const int Channels = 2;
		private const double MinDb = -90.0;

		// Long-term adaptation constants (deliberately slow).
		private const double NoiseFloorDownTau = 0.5;   // follow a falling noise floor quickly
		private const double NoiseFloorUpTau = 20.0;    // let it drift up very slowly
		private const double PeakDecayDbPerSec = 6.0;
		private const double AdaptIntervalSec = 1.0;
		private const double AdaptStep = 0.25;          // rate limit toward the new bound
		private const double MinReleaseSec = 0.3;
		private const double MaxReleaseSec = 2.5;

		private readonly EqualizerSettings settings;

		// Audio-thread-only state.
		private double smoothedLevelDb = MinDb;
		private double currentGainDb;
		private double noiseFloorDb = MinDb;
		private double peakDb = MinDb;
		private double effectiveMaxGainDb = 15.0;
		private double adaptAccum;

		// Boost-ceiling lock. The ceiling is decided once per track (so the gain cannot
		// drift mid-track), but only after real signal has been seen: the first block of
		// a track is often silence or a fade-in, and deriving the ceiling from it pinned
		// the whole track at the maximum boost.
		private const double BoostLockSeconds = 1.0;
		private bool boostWindowArmed;
		private bool boostWindowStarted;
		private bool boostCeilingLocked;
		private double boostWindowElapsed;
		private double boostWindowMaxLevelDb = MinDb;

		// Shared read-only snapshot for the command thread.
		private volatile float reportedGainDb;
		private volatile float reportedEffectiveMaxGainDb = 15f;

		public AdaptiveEqualizerPipe(EqualizerSettings settings) => this.settings = settings;

		public IAudioPassiveConsumer? OutStream { get; set; }
		public bool Active => OutStream?.Active ?? false;

		public float ReportedGainDb => reportedGainDb;
		public float EffectiveMaxGainDb => reportedEffectiveMaxGainDb;

		public void RequestReset() => Interlocked.Exchange(ref settings.ResetRequested, 1);

		/// <summary>Gain already applied upstream by the user volume (1 = none).</summary>
		public float UserVolumeFactor
		{
			get => settings.UserVolumeFactor;
			set => settings.UserVolumeFactor = value < 1e-4f ? 1e-4f : (value > 1f ? 1f : value);
		}

		/// <summary>Freeze gain and level tracking (an announcement is ducking the music).</summary>
		public bool HoldGain
		{
			get => settings.HoldGain;
			set => settings.HoldGain = value;
		}

		/// <summary>Sets the initial adaptive bound so a restored maxgain applies immediately.</summary>
		public void SeedEffectiveMaxGain(float maxGainDb)
		{
			effectiveMaxGainDb = maxGainDb;
			reportedEffectiveMaxGainDb = maxGainDb;
		}

		public void Write(Span<byte> data, Meta? meta)
		{
			if (OutStream is null)
				return;

			if (settings.Enabled && data.Length >= Channels * sizeof(short))
			{
				// DSP must never be able to break playback.
				try { Process(data); }
				catch { /* ignore */ }
			}

			OutStream.Write(data, meta);
		}

		private void Process(Span<byte> data)
		{
			var samples = MemoryMarshal.Cast<byte, short>(data);
			int frames = samples.Length / Channels;
			if (frames <= 0)
				return;
			double dt = (double)frames / SampleRate;

			// 1) Block RMS on the unmodified input.
			double sum = 0.0;
			for (int i = 0; i < samples.Length; i++)
			{
				double s = samples[i] * (1.0 / 32768.0);
				sum += s * s;
			}
			double levelDb = 20.0 * Math.Log10(Math.Sqrt(sum / samples.Length) + 1e-9);
			if (levelDb < MinDb) levelDb = MinDb;

			// The pipe sits *after* MusicVolumeProducer, so the signal it sees already
			// carries the user's volume. Normalizing that away would undo `!volume`
			// (and every announcement's duck), so the target moves with that gain.
			double userFactor = settings.UserVolumeFactor;
			if (userFactor < 1e-4) userFactor = 1e-4;
			double userDb = 20.0 * Math.Log10(userFactor);

			// 2) If a reset was requested, forget the per-track statistics first.
			if (Interlocked.Exchange(ref settings.ResetRequested, 0) != 0)
			{
				noiseFloorDb = levelDb;
				peakDb = levelDb;
				adaptAccum = 0.0;
				// Carry no gain or level estimate across the track boundary: the next
				// track starts from its own first block, not from wherever the previous
				// one ended (usually a quiet outro, which used to leave a boost behind).
				smoothedLevelDb = levelDb;
				// The first block must not decide the ceiling (see the fields above). Start at
				// no boost and arm the window; step 3b locks it once audible material arrives.
				// Starting at 0 also removes the old unconditional +3 dB: a track that is
				// already loud enough must not be amplified just because the ceiling had a
				// positive lower bound.
				boostWindowArmed = true;
				boostWindowStarted = false;
				boostCeilingLocked = false;
				boostWindowElapsed = 0.0;
				boostWindowMaxLevelDb = MinDb;
				effectiveMaxGainDb = 0.0;
				currentGainDb = Clamp((settings.TargetDb + userDb) - levelDb, -settings.MaxCutDb, effectiveMaxGainDb);
			}

			// 3) Slow adaptation of the constraint parameters (uses the raw level,
			//    so the applied gain does not feed back into the measurement).
			if (settings.Adaptive)
				UpdateAdaptive(levelDb, dt);
			else
				effectiveMaxGainDb = settings.MaxGainDb;

			// 4) Noise gate: below the gate we neither measure toward the target nor move
			//    the gain, otherwise silence would let the gain drift up to its maximum.
			bool gated = levelDb < settings.GateDb;
			double levelForSmoothing = gated ? settings.GateDb : levelDb;

			// 3b) Lock the boost ceiling from the first second of *actual* signal.
			//     Blocks that are digitally silent (clamped to MinDb) neither start nor feed
			//     the window, so a silent intro leaves the ceiling at 0 until music is heard.
			//     The window keeps the *highest* level seen: with ceiling = NoiseCeiling -
			//     level, a louder block yields a smaller boost, so the loudest part of the
			//     intro sets the bound and the track is never boosted more than its opening
			//     warrants. Note this deliberately does not consult `gated`: a user volume
			//     turned far down makes real music sit below GateDb, and treating that as
			//     silence would lock the ceiling at 0 for the whole track.
			if (settings.Adaptive && boostWindowArmed && !boostCeilingLocked && levelDb > MinDb)
			{
				if (!boostWindowStarted)
				{
					boostWindowStarted = true;
					boostWindowElapsed = 0.0;
					boostWindowMaxLevelDb = levelDb;
				}
				else if (levelDb > boostWindowMaxLevelDb)
				{
					boostWindowMaxLevelDb = levelDb;
				}

				boostWindowElapsed += dt;
				if (boostWindowElapsed >= BoostLockSeconds)
				{
					// Lower bound 0: a track that is already at or above the ceiling's usable
					// range must not be amplified at all.
					effectiveMaxGainDb = Clamp(settings.NoiseCeilingDb - boostWindowMaxLevelDb, 0.0, settings.MaxGainDb);
					// Position the gain for this track's level right away, as the old reset did.
					// Letting step 7 fade in from 0 would leave the first seconds of a quiet
					// track audibly too soft (its release constant is 2 s), and a gated track
					// never reaches step 7 at all.
					currentGainDb = Clamp((settings.TargetDb + userDb) - boostWindowMaxLevelDb, -settings.MaxCutDb, effectiveMaxGainDb);
					boostCeilingLocked = true;
				}
			}

			// 5) Smooth the level (attack when it rises, release when it falls).
			//    Frozen while an announcement holds the gain: the ducked music would
			//    otherwise drag the estimate down and the AGC would fight the duck.
			bool hold = settings.HoldGain;
			double levelTau = levelDb > smoothedLevelDb ? settings.RmsAttack : settings.RmsRelease;
			if (!hold)
				smoothedLevelDb = Smooth(smoothedLevelDb, levelForSmoothing, dt, levelTau);

			// 6) Desired gain: bring the smoothed level to the target (shifted by the
			//    user's own volume), but never boost more than the (possibly adapted)
			//    maximum, and never cut more than MaxCutDb.
			double desiredGainDb = (settings.TargetDb + userDb) - smoothedLevelDb;
			desiredGainDb = Math.Min(desiredGainDb, effectiveMaxGainDb);
			desiredGainDb = Math.Max(desiredGainDb, -settings.MaxCutDb);

			// 7) Smooth the gain itself (held while gated or ducked). Cutting reacts
			//    faster than boosting - the usual AGC convention.
			if (!gated && !hold)
			{
				double gainTau = desiredGainDb < currentGainDb ? settings.GainAttack : settings.GainRelease;
				currentGainDb = Smooth(currentGainDb, desiredGainDb, dt, gainTau);
			}

			// 8) Apply the gain in place, clamping to avoid overflow.
			double gain = Math.Pow(10.0, currentGainDb / 20.0);
			for (int i = 0; i < samples.Length; i++)
			{
				int v = (int)(samples[i] * gain);
				if (v > short.MaxValue) v = short.MaxValue;
				else if (v < short.MinValue) v = short.MinValue;
				samples[i] = (short)v;
			}

			reportedGainDb = (float)currentGainDb;
			reportedEffectiveMaxGainDb = (float)effectiveMaxGainDb;
		}

		private void UpdateAdaptive(double levelDb, double dt)
		{
			// Noise floor: fall quickly, rise very slowly.
			double nfTau = levelDb < noiseFloorDb ? NoiseFloorDownTau : NoiseFloorUpTau;
			noiseFloorDb = Smooth(noiseFloorDb, levelDb, dt, nfTau);

			// Peak envelope: instant attack, slow decay.
			peakDb = Math.Max(peakDb - PeakDecayDbPerSec * dt, levelDb);

			// Update the derived bounds at most once per second, rate limited.
			adaptAccum += dt;
			if (adaptAccum < AdaptIntervalSec)
				return;
			adaptAccum = 0.0;

			// The boost ceiling is fixed once per track (see the reset branch in
			// Process). Any in-track movement -- up or down -- is heard as the volume
			// drifting, so only the release time keeps adapting here.

			// Release time: wider dynamics get a longer release to avoid pumping.
			double dynamicRange = Math.Max(0.0, peakDb - noiseFloorDb);
			double targetRelease = Clamp(MinReleaseSec + dynamicRange * 0.03, MinReleaseSec, MaxReleaseSec);
			if (Math.Abs(targetRelease - settings.GainRelease) > 0.1)
				settings.GainRelease = (float)(settings.GainRelease + (targetRelease - settings.GainRelease) * AdaptStep);
		}

		private static double Smooth(double current, double target, double dt, double tau)
		{
			if (tau <= 1e-6)
				return target;
			double coef = Math.Exp(-dt / tau);
			return target + (current - target) * coef;
		}

		private static double Clamp(double v, double lo, double hi)
			=> v < lo ? lo : (v > hi ? hi : v);
	}
}
