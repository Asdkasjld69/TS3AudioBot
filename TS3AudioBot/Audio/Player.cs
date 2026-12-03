// TS3AudioBot - An advanced Musicbot for Teamspeak 3
// Copyright (C) 2017  TS3AudioBot contributors
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the Open Software License v. 3.0
//
// You should have received a copy of the Open Software License along with this
// program. If not, see <https://opensource.org/licenses/OSL-3.0>.

using System;
using System.Threading.Tasks;
using TS3AudioBot.Config;
using TS3AudioBot.Helper;
using TS3AudioBot.ResourceFactories;
using TSLib;
using TSLib.Audio;
using TSLib.Helper;
using TSLib.Scheduler;

namespace TS3AudioBot.Audio
{
	public class Player : IDisposable
	{
		private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();
		private const Codec SendCodec = Codec.OpusMusic;
		private readonly DedicatedTaskScheduler scheduler;
		private readonly ConfToolsFfmpeg ffmpegConfig;
		private readonly ConfAudio audioConfig;
		private readonly Id id;
		/// <summary>Protects all access to <see cref="standbyFfmpeg"/>.</summary>
		private readonly object standbyLock = new object();
		/// <summary>The pre-started ffmpeg instance waiting to be activated on the next loop iteration.</summary>
		private FfmpegProducer? standbyFfmpeg;

		public IPlayerSource? CurrentPlayerSource { get; private set; }
		/// <summary>True if a pre-started source for the next loop iteration is ready.</summary>
		public bool IsPreloaded { get { lock (standbyLock) return standbyFfmpeg != null; } }
		/// <summary>The scheduler all playback events run on. Use it to serialize access to this instance.</summary>
		public DedicatedTaskScheduler Scheduler => scheduler;
		public StallCheckPipe StallCheckPipe { get; }
		/// <summary>Kept for API compatibility; no longer part of the output chain.
		/// Volume is applied per music source by <see cref="MusicVolumeProducer"/>.</summary>
		public VolumePipe VolumePipe { get; }
		public FfmpegProducer FfmpegProducer { get; }
		/// <summary>Wraps the current music source so volume applies to music only.</summary>
		public MusicVolumeProducer MusicVolume { get; }
		public PreciseTimedPipe TimePipe { get; }
		public PassiveMergePipe MergePipe { get; }
		public EncoderPipe EncoderPipe { get; }
		public IAudioPassiveConsumer? PlayerSink { get; private set; }

		public Player(ConfRoot confRoot, ConfBot config, DedicatedTaskScheduler scheduler, Id id)
		{
			this.scheduler = scheduler;
			this.id = id;
			ffmpegConfig = confRoot.Tools.Ffmpeg;
			audioConfig = config.Audio;

			FfmpegProducer = new FfmpegProducer(ffmpegConfig, audioConfig, scheduler, id);
			StallCheckPipe = new StallCheckPipe();
			VolumePipe = new VolumePipe();
			MusicVolume = new MusicVolumeProducer();
			EncoderPipe = new EncoderPipe(SendCodec) { Bitrate = ScaleBitrate(config.Audio.Bitrate) };
			// Fades are counted in samples, so the wrapper needs the output rate.
			MusicVolume.SampleRate = EncoderPipe.SampleRate;
			// ...and the channel count: the music source is interleaved stereo, and a
			// ramp step consumes one short, so without this a 0.5 s fade lasts 0.25 s.
			MusicVolume.Channels = FfmpegProducer.Channels;
			TimePipe = new PreciseTimedPipe(EncoderPipe, id) { ReadBufferSize = EncoderPipe.PacketSize };
			MergePipe = new PassiveMergePipe();

			config.Audio.Bitrate.Changed += (s, e) => EncoderPipe.Bitrate = ScaleBitrate(e.NewValue);

			// The music wrapper is a permanent member of the mix so its gain can be
			// changed without touching the merge list. VolumePipe is deliberately not
			// in this chain anymore: it would scale mixed-in voice as well.
			MergePipe.Add(MusicVolume);
			MergePipe.Into(TimePipe).Chain<CheckActivePipe>().Chain(StallCheckPipe).Chain(EncoderPipe);

			Volume = config.Audio.Volume.Default;
		}

		public void SetTarget(IAudioPassiveConsumer target)
		{
			PlayerSink = target;
			EncoderPipe.Chain(target);
		}

		private static int ScaleBitrate(int value) => Tools.Clamp(value, 1, 255) * 1000;

		public event AsyncEventHandler? OnSongEnd;
		public event AsyncEventHandler<SongInfoChanged>? OnSongUpdated;

		private void TriggerSongEnd(object? o, EventArgs e) => scheduler.InvokeAsync(() => OnSongEnd.InvokeAsync(this, EventArgs.Empty));
		private void TriggerSongUpdated(object? o, SongInfoChanged e) => scheduler.InvokeAsync(() => OnSongUpdated.InvokeAsync(this, e));

		public async Task Play(PlayResource res)
		{
			DiscardStandby();
			if (res is MediaPlayResource mres && mres.IsIcyStream)
				await FfmpegProducer.AudioStartIcy(res.PlayUri);
			else
				await FfmpegProducer.AudioStart(res.PlayUri, res.PlayInfo?.StartOffset);
			Play(FfmpegProducer);
		}

		public void Play(IPlayerSource source) => AttachSource(source);

		private void AttachSource(IPlayerSource source)
		{
			var oldSource = CurrentPlayerSource;
			if (oldSource != source)
			{
				// Clean up old
				CleanSource(oldSource);
				// Set events
				source.OnSongEnd += TriggerSongEnd;
				source.OnSongUpdated += TriggerSongUpdated;
			}
			// Always (re)attach the wrapper. Stop() detaches it (Inner = null) so a
			// disposed producer cannot keep feeding the mix, but it deliberately leaves
			// CurrentPlayerSource set -- and the next play usually reuses the same
			// FfmpegProducer instance, so the reference check above skips both. Left
			// inside the if, that leaves Inner null: MusicVolumeProducer.Read returns 0,
			// the read loop returns immediately, and ffmpeg blocks forever on pipe_write
			// while the position stays at 0:00.
			MusicVolume.Inner = source;
			CurrentPlayerSource = source;
			// Start Ticker
			TimePipe.AudioTimer.Reset();
			TimePipe.Paused = false;
		}

		/// <summary>
		/// Pre-starts the given resource in a standby ffmpeg instance without hooking it into the
		/// playback pipeline yet. Its decoded output accumulates in the OS pipe buffer, so once
		/// activated it can deliver audio immediately (gapless loop). Call on the scheduler thread.
		/// </summary>
		public void Preload(PlayResource res)
		{
			lock (standbyLock)
			{
				DiscardStandby();
				if (res is MediaPlayResource mres && mres.IsIcyStream)
					return; // Live streams have no known end and can't be preloaded

				var standby = new FfmpegProducer(ffmpegConfig, audioConfig, scheduler, id);
				_ = standby.AudioStart(res.PlayUri, res.PlayInfo?.StartOffset);
				standbyFfmpeg = standby;
			}
		}

		/// <summary>
		/// Activates the preloaded standby source if one is ready. The old (ended) source is
		/// removed and disposed and the standby becomes the new current source.
		/// Returns false if no preloaded source is available.
		/// </summary>
		public bool TryActivatePreloaded()
		{
			FfmpegProducer? standby;
			lock (standbyLock)
			{
				standby = standbyFfmpeg;
				standbyFfmpeg = null;
			}
			if (standby is null)
				return false;
			AttachSource(standby);
			return true;
		}

		private void DiscardStandby()
		{
			lock (standbyLock)
			{
				var standby = standbyFfmpeg;
				standbyFfmpeg = null;
				standby?.Dispose();
			}
		}

		private void CleanSource(IPlayerSource? source)
		{
			if (source is null)
				return;
			source.OnSongEnd -= TriggerSongEnd;
			source.OnSongUpdated -= TriggerSongUpdated;
			if (ReferenceEquals(MusicVolume.Inner, source))
				MusicVolume.Inner = null;
			source.Dispose();
		}

		public void Stop()
		{
			DiscardStandby();
			// Detach first: the merge list no longer holds music sources directly,
			// so leaving the inner source set would keep feeding a disposed producer.
			MusicVolume.Inner = null;
			CurrentPlayerSource?.Dispose();
			// CountLive 1 means nothing but the fixed music wrapper is left (no voice either).
			// The live count matters here: MergePipe.Count lags one read cycle behind Add,
			// so a voice announced moments ago would be paused by mistake.
			if (MergePipe.CountLive <= 1)
				TimePipe.Paused = true;
		}

		public void StopAll()
		{
			Stop();
			TimePipe.Paused = true;
			MergePipe.Dispose();
		}

		public TimeSpan? Length => CurrentPlayerSource?.Length;

		public TimeSpan? Position => CurrentPlayerSource?.Position;

		public Task Seek(TimeSpan position) => CurrentPlayerSource?.Seek(position) ?? Task.CompletedTask;

		/// <summary>
		/// Music volume in human units (0-100). Does not affect voice announcements.
		/// This is the user's setting: temporary ducking is reported separately by
		/// <see cref="EffectiveVolumeFactor"/> and never leaks into this value, so a
		/// relative "volume +10" issued during an announcement still works on the setting.
		/// </summary>
		public float Volume
		{
			get { lock (gainLock) return AudioValues.FactorToHumanVolume(volumeFactor); }
			set
			{
				lock (gainLock)
				{
					volumeFactor = AudioValues.HumanVolumeToFactor(value);
					ApplyGain();
				}
			}
		}

		/// <summary>The gain music is actually played at, including any ducking.</summary>
		public float EffectiveVolumeFactor
		{
			get { lock (gainLock) return volumeFactor * duckFactor; }
		}

		private readonly object gainLock = new object();
		private float volumeFactor = 1f;
		/// <summary>Extra factor applied on top of <see cref="Volume"/>, used to duck
		/// music under a voice announcement without clobbering the user's setting.</summary>
		private float duckFactor = 1f;

		/// <summary>How long music takes to swell back after an announcement.</summary>
		public static readonly TimeSpan MusicUnduckFade = TimeSpan.FromMilliseconds(500);

		/// <summary>
		/// Temporarily scales music down without changing <see cref="Volume"/>.
		/// 1 = no ducking. Voice announcements are unaffected because they bypass
		/// the music wrapper entirely.
		///
		/// Ducking down is immediate so the voice is clean from its first syllable;
		/// coming back up is a 0.5s linear fade, because a hard jump from 25% to the
		/// user's setting is audible as a click-and-swell right when the sentence ends.
		/// </summary>
		public float MusicDuckFactor
		{
			get { lock (gainLock) return duckFactor; }
			set
			{
				var clamped = value < 0 ? 0f : (value > 1 ? 1f : value);
				var fadesUp = false;
				var beforeGain = 0f;
				var afterGain = 0f;
				lock (gainLock)
				{
					var rising = clamped > duckFactor;
					var beforeFactor = volumeFactor * duckFactor;
					duckFactor = clamped;
					if (rising)
					{
						MusicVolume.RampGainTo(volumeFactor * duckFactor, MusicUnduckFade);
						fadesUp = true;
						beforeGain = AudioValues.FactorToHumanVolume(beforeFactor);
						afterGain = AudioValues.FactorToHumanVolume(volumeFactor * duckFactor);
					}
					else
					{
						ApplyGain();
					}
				}
				// Outside the lock: Read() takes the same lock, and logging can block.
				if (fadesUp)
					Log.Info("音乐音量 {0:0.#} -> {1:0.#}，{2:0}ms 线性淡入",
						beforeGain, afterGain, MusicUnduckFade.TotalMilliseconds);
			}
		}

		/// <summary>Must be called with <see cref="gainLock"/> held.</summary>
		private void ApplyGain() => MusicVolume.Gain = volumeFactor * duckFactor;

		public bool Paused
		{
			get => TimePipe.Paused;
			set => TimePipe.Paused = value;
		}

		// Extras

		public void SetStall() => StallCheckPipe.SetStall();

		[Obsolete(AttributeStrings.UnderDevelopment)]
		public void MixInStreamOnce(IPlayerSource producer)
		{
			producer.OnSongEnd += (s, e) =>
			{
				MergePipe.Remove(producer);
				producer.Dispose();
			};
			MergePipe.Add(producer);
			TimePipe.Paused = false;
		}

		public void Dispose()
		{
			StopAll();
			CleanSource(CurrentPlayerSource);
			TimePipe.Dispose();
			FfmpegProducer.Dispose();
			EncoderPipe.Dispose();
		}
	}
}
