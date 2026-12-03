// TS3AudioBot - An advanced Musicbot for Teamspeak 3
// Copyright (C) 2017  TS3AudioBot contributors
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the Open Software License v. 3.0
//
// You should have received a copy of the Open Software License along with this
// program. If not, see <https://opensource.org/licenses/OSL-3.0>.

using System;
using System.Runtime.InteropServices;
using TSLib.Audio;

namespace TS3AudioBot.Audio
{
	/// <summary>
	/// Applies the music volume to a single producer instead of to the whole mix.
	///
	/// Previously the volume lived in a <see cref="VolumePipe"/> on the shared output
	/// chain, so it scaled everything that passed there -- including voice announcements
	/// mixed into <see cref="PassiveMergePipe"/>. Moving it down to the music source keeps
	/// the <c>volume</c> command about music only, and lets other producers (TTS) stay
	/// at full scale.
	///
	/// Gain can be set instantly or ramped. Ramping advances per audio sample rather than
	/// per wall-clock tick: the read loop only pulls data when the output buffer needs it,
	/// so a timer would drift and a short buffer would end the fade early. Counting samples
	/// makes a "0.5 second fade" exactly 0.5 seconds of audio, whatever the scheduling does.
	/// </summary>
	public sealed class MusicVolumeProducer : IAudioPassiveProducer
	{
		private readonly object gainLock = new object();
		private IAudioPassiveProducer? inner;

		/// <summary>Gain currently being applied to samples.</summary>
		private float gain = 1f;
		/// <summary>Gain the ramp (if any) is heading to.</summary>
		private float target = 1f;
		/// <summary>Samples left in the active ramp; 0 means no ramp.</summary>
		private long rampSamplesLeft;
		/// <summary>Per-sample increment while <see cref="rampSamplesLeft"/> > 0.</summary>
		private float rampStep;
		private int sampleRate = 48000;
		/// <summary>Channels in the interleaved stream this wrapper sees.
		/// Defaults to mono so a producer that is never told otherwise keeps the
		/// original "one ramp step per short" behaviour; Player sets it from the
		/// music source (stereo).</summary>
		private int channels = 1;

		/// <summary>The music source this wrapper currently feeds from. May be null.</summary>
		public IAudioPassiveProducer? Inner
		{
			get => inner;
			set => inner = value;
		}

		/// <summary>Sample rate used to turn a ramp duration into a sample count.</summary>
		public int SampleRate
		{
			get { lock (gainLock) return sampleRate; }
			set { lock (gainLock) sampleRate = value > 0 ? value : 48000; }
		}

		/// <summary>
		/// Interleaved channel count of the stream being scaled. A ramp advances one
		/// step per <em>short</em>, so the duration has to be multiplied by this or a
		/// stereo stream finishes the fade in half the requested time.
		/// </summary>
		public int Channels
		{
			get { lock (gainLock) return channels; }
			set { lock (gainLock) channels = value > 0 ? value : 1; }
		}

		/// <summary>True while a fade is in progress (used to freeze downstream AGC).</summary>
		public bool IsRamping
		{
			get { lock (gainLock) return rampSamplesLeft > 0; }
		}

		/// <summary>
		/// Linear gain in [0, 1]; out-of-range values are clamped. Setting this is
		/// instantaneous and cancels any ramp in progress.
		/// </summary>
		public float Gain
		{
			get { lock (gainLock) return target; }
			set
			{
				var clamped = Clamp(value);
				lock (gainLock)
				{
					target = clamped;
					gain = clamped;
					rampSamplesLeft = 0;
					rampStep = 0f;
				}
			}
		}

		/// <summary>
		/// Linearly move the gain to <paramref name="value"/> over <paramref name="duration"/>.
		/// The move is measured in samples, so the fade always spans that much audio.
		/// A zero or negative duration degrades to an instant change.
		/// </summary>
		public void RampGainTo(float value, TimeSpan duration)
		{
			var clamped = Clamp(value);
			lock (gainLock)
			{
				target = clamped;

				var samples = (long)(duration.TotalSeconds * sampleRate * channels);
				if (samples <= 0 || Math.Abs(clamped - gain) < 1e-4f)
				{
					gain = clamped;
					rampSamplesLeft = 0;
					rampStep = 0f;
					return;
				}

				rampSamplesLeft = samples;
				rampStep = (clamped - gain) / samples;
			}
		}

		private static float Clamp(float value) => value < 0f ? 0f : (value > 1f ? 1f : value);

		public int Read(byte[] buffer, int offset, int length, out Meta? meta)
		{
			meta = null;
			var source = inner;
			if (source is null)
				return 0;

			var read = source.Read(buffer, offset, length, out meta);
			if (read <= 0)
				return read;

			// Cast<short> needs whole samples; a stray odd byte simply stays untouched.
			var usable = read & ~1;
			if (usable <= 0)
				return read;

			lock (gainLock)
				ApplyGain(buffer, offset, usable);

			return read;
		}

		/// <summary>Must be called with <see cref="gainLock"/> held.</summary>
		private void ApplyGain(byte[] buffer, int offset, int count)
		{
			var samples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(offset, count));
			var i = 0;

			// Fade region: advance one step per sample.
			while (i < samples.Length && rampSamplesLeft > 0)
			{
				samples[i] = Scale(samples[i], gain);
				gain += rampStep;
				rampSamplesLeft--;
				i++;
				if (rampSamplesLeft == 0)
				{
					// Land exactly on the target; accumulated float error would
					// otherwise leave the gain a hair off (audible as a tiny click
					// on the next announcement's duck).
					gain = target;
					rampStep = 0f;
				}
			}

			// Steady region: the whole remainder shares one gain.
			if (i >= samples.Length)
				return;

			var steady = gain;
			if (steady == 1f)
				return;
			if (steady == 0f)
			{
				samples.Slice(i).Fill(0);
				return;
			}
			for (; i < samples.Length; i++)
				samples[i] = Scale(samples[i], steady);
		}

		/// <summary>Gain is in [0,1], so the product can never clip.</summary>
		private static short Scale(short sample, float gain) => (short)(sample * gain);

		public void Dispose()
		{
			// The inner source is owned (and disposed) by Player, not by this wrapper.
			inner = null;
		}
	}
}
