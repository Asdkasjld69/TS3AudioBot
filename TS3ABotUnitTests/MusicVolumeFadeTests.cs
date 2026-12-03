using System;
using System.Collections.Generic;
using NUnit.Framework;
using TS3AudioBot.Audio;
using TSLib.Audio;

namespace TS3ABotUnitTests
{
	/// <summary>
	/// Fade behaviour of the music volume wrapper. These are sample-level assertions:
	/// "0.5 seconds" must mean exactly 0.5s of audio, not "a timer fired roughly then".
	/// </summary>
	[TestFixture]
	public class MusicVolumeFadeTests
	{
		private const int Rate = 48000;

		/// <summary>Produces a constant-amplitude mono-ish PCM stream and records what it handed out.</summary>
		private sealed class ConstantSource : IAudioPassiveProducer
		{
			private readonly short value;
			public ConstantSource(short value) { this.value = value; }

			public int Read(byte[] buffer, int offset, int length, out Meta meta)
			{
				meta = null;
				var usable = length & ~1;
				for (var i = 0; i < usable; i += 2)
				{
					buffer[offset + i] = (byte)(value & 0xFF);
					buffer[offset + i + 1] = (byte)((value >> 8) & 0xFF);
				}
				return usable;
			}

			public void Dispose() { }
		}

		private static MusicVolumeProducer Make(float gain, out ConstantSource source)
		{
			source = new ConstantSource(10000);
			var volume = new MusicVolumeProducer { Inner = source, SampleRate = Rate };
			volume.Gain = gain;
			return volume;
		}

		/// <summary>Pulls <paramref name="seconds"/> worth of mono samples and returns them.</summary>
		private static List<short> Pump(MusicVolumeProducer volume, double seconds)
		{
			var total = (int)(seconds * Rate);
			var result = new List<short>(total);
			var buffer = new byte[4096];
			while (result.Count < total)
			{
				var read = volume.Read(buffer, 0, buffer.Length, out _);
				if (read <= 0)
					break;
				for (var i = 0; i + 1 < read; i += 2)
					result.Add((short)(buffer[i] | (buffer[i + 1] << 8)));
				// Stop as soon as the requested span is covered.
				if (result.Count >= total)
					break;
			}
			return result;
		}

		[Test]
		public void DuckDownIsImmediate()
		{
			var volume = Make(1f, out _);

			// 1 -> 0.25 with no ramp requested: must apply from the very first sample.
			volume.Gain = 0.25f;
			var samples = Pump(volume, 0.05);

			Assert.Greater(samples.Count, 0);
			foreach (var s in samples)
				Assert.AreEqual(2500, s, "ducking must be instantaneous");
		}

		[Test]
		public void UnduckFadeSpansExactlyHalfASecond()
		{
			const double fadeSeconds = 0.5;
			var volume = Make(0.2f, out _);

			// Ramp 0.2 -> 1.0 over 0.5s of audio.
			volume.RampGainTo(1f, TimeSpan.FromSeconds(fadeSeconds));
			var samples = Pump(volume, fadeSeconds + 0.25);

			var fadeSamples = (int)(fadeSeconds * Rate);

			// During the fade the gain must rise monotonically from 0.2 towards 1.0.
			var previous = int.MinValue;
			for (var i = 0; i < fadeSamples && i < samples.Count; i++)
			{
				Assert.GreaterOrEqual(samples[i], previous, "fade must not jump backwards");
				previous = samples[i];
			}

			// Right at the end of the fade it must already be at full scale.
			Assert.AreEqual(10000, samples[fadeSamples], "fade must land on the target gain");
			foreach (var s in samples.GetRange(fadeSamples + 1, samples.Count - fadeSamples - 1))
				Assert.AreEqual(10000, s, "gain must stay at target after the fade");
		}

		[Test]
		public void UnduckFadeStartIsNearTheDuckedLevel()
		{
			var volume = Make(0.25f, out _);
			volume.RampGainTo(1f, TimeSpan.FromMilliseconds(500));
			var samples = Pump(volume, 0.01);

			Assert.Greater(samples.Count, 0);
			// First sample keeps the ducked gain (0.25 * 10000), not the target.
			Assert.AreEqual(2500, samples[0]);
			Assert.Less(samples[0], 10000);
		}

		[Test]
		public void InstantGainCancelsRunningFade()
		{
			var volume = Make(0.2f, out _);
			volume.RampGainTo(1f, TimeSpan.FromSeconds(0.5));
			Pump(volume, 0.1);

			// A user volume change during the fade takes over immediately.
			volume.Gain = 0.5f;
			var samples = Pump(volume, 0.05);

			Assert.Greater(samples.Count, 0);
			foreach (var s in samples)
				Assert.AreEqual(5000, s, "an explicit gain must cancel the fade");
		}

		[Test]
		public void FadeToSameLevelDoesNothing()
		{
			var volume = Make(1f, out _);
			volume.RampGainTo(1f, TimeSpan.FromMilliseconds(500));
			var samples = Pump(volume, 0.05);

			Assert.Greater(samples.Count, 0);
			foreach (var s in samples)
				Assert.AreEqual(10000, s);
		}

		[Test]
		public void GainIsClamped()
		{
			var volume = Make(1f, out _);
			volume.Gain = 5f;
			Assert.AreEqual(1f, volume.Gain);

			volume.Gain = -1f;
			Assert.AreEqual(0f, volume.Gain);

			// A zero gain must silence without touching sample alignment.
			var samples = Pump(volume, 0.01);
			Assert.Greater(samples.Count, 0);
			foreach (var s in samples)
				Assert.AreEqual(0, s);
		}
	}
}
