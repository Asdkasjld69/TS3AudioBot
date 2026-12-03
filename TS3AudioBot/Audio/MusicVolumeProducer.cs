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
	/// </summary>
	public sealed class MusicVolumeProducer : IAudioPassiveProducer
	{
		private readonly object gainLock = new object();
		private IAudioPassiveProducer? inner;
		private float gain = 1f;

		/// <summary>The music source this wrapper currently feeds from. May be null.</summary>
		public IAudioPassiveProducer? Inner
		{
			get => inner;
			set => inner = value;
		}

		/// <summary>Linear gain in [0, 1]; values above 1 are clamped to avoid clipping.</summary>
		public float Gain
		{
			get { lock (gainLock) return gain; }
			set { lock (gainLock) gain = value < 0 ? 0 : (value > 1 ? 1 : value); }
		}

		public int Read(byte[] buffer, int offset, int length, out Meta? meta)
		{
			meta = null;
			var source = inner;
			if (source is null)
				return 0;

			var read = source.Read(buffer, offset, length, out meta);
			if (read <= 0)
				return read;

			float volume;
			lock (gainLock)
				volume = gain;

			if (volume != 1f)
			{
				if (volume == 0f)
				{
					Array.Clear(buffer, offset, read);
				}
				else
				{
					// Same arithmetic as VolumePipe: the only non-trivial case is
					// volume < 1, and that cannot clip.
					var samples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(offset, read));
					for (var i = 0; i < samples.Length; i++)
						samples[i] = (short)(samples[i] * volume);
				}
			}

			return read;
		}

		public void Dispose()
		{
			// The inner source is owned (and disposed) by Player, not by this wrapper.
			inner = null;
		}
	}
}
