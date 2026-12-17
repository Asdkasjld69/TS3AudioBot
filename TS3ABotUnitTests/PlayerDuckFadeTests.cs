using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using TS3AudioBot.Audio;
using TS3AudioBot.Config;
using TSLib.Audio;
using TSLib.Scheduler;

namespace TS3ABotUnitTests
{
	/// <summary>
	/// Ducking through <see cref="Player.HoldMusicDucked"/> / <see cref="Player.ReleaseMusicDucked"/>
	/// is shared by every voice track (ChatBridge TTS and the news track). Both the duck
	/// down and the release must be 0.5s linear ramps, not an instant jump.
	/// </summary>
	[TestFixture]
	public class PlayerDuckFadeTests
	{
		private sealed class ConstantSource : IPlayerSource
		{
			private readonly short value;

			public event EventHandler OnSongEnd;
			public event EventHandler<SongInfoChanged> OnSongUpdated;

			public ConstantSource(short value) { this.value = value; }

			public TimeSpan? Length => TimeSpan.FromMinutes(1);
			public TimeSpan? Position => TimeSpan.Zero;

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

			public Task Seek(TimeSpan position) => Task.CompletedTask;

			public void Dispose()
			{
				_ = OnSongEnd;
				_ = OnSongUpdated;
			}
		}

		private static Player MakePlayer(out DedicatedTaskScheduler scheduler)
		{
			var confRoot = new ConfRoot();
			scheduler = new DedicatedTaskScheduler(default);
			return new Player(confRoot, confRoot.Bot, scheduler, default);
		}

		private static List<short> ReadSamples(MusicVolumeProducer volume, int count)
		{
			var result = new List<short>(count);
			var buffer = new byte[64 * 1024];
			while (result.Count < count)
			{
				var read = volume.Read(buffer, 0, buffer.Length, out _);
				if (read <= 0)
					break;
				for (var i = 0; i + 1 < read && result.Count < count; i += 2)
					result.Add((short)(buffer[i] | (buffer[i + 1] << 8)));
			}
			return result;
		}

		[Test]
		public void HoldAndReleaseRampMusicOverHalfASecond()
		{
			var player = MakePlayer(out var scheduler);
			try
			{
				player.Volume = 100f;
				player.Play(new ConstantSource(10000));

				var volume = player.MusicVolume;
				var steady = ReadSamples(volume, 16);
				Assert.Greater(steady.Count, 0);
				var full = steady[0];
				Assert.Greater(full, 9000, "precondition: music is audible at full gain");

				// 0.5s of 48kHz interleaved stereo PCM = 48000 shorts.
				const int fadeSamples = 48000;

				var holder = new object();
				player.HoldMusicDucked(holder, 0.25f);
				var down = ReadSamples(volume, fadeSamples + 1024);
				Assert.GreaterOrEqual(down.Count, fadeSamples + 1);
				Assert.That(down[0], Is.GreaterThan(full - 2),
					"ducking down must start from the current gain, not jump to the duck factor");
				for (var i = 1; i < down.Count; i++)
					Assert.LessOrEqual(down[i], down[i - 1], "the duck down fade must be monotonic");
				Assert.That(down[fadeSamples / 2], Is.InRange(full * 0.55, full * 0.75),
					"halfway through the cut the gain should be about halfway between both ends");

				var expectedDucked = (short)(10000 * player.EffectiveVolumeFactor);
				Assert.That(down[fadeSamples], Is.EqualTo(expectedDucked).Within(2),
					"the duck down must land exactly on the duck factor after 0.5s");
				Assert.AreEqual(down[fadeSamples], down[down.Count - 1]);

				player.ReleaseMusicDucked(holder);
				var up = ReadSamples(volume, fadeSamples + 1024);
				Assert.That(up[0], Is.LessThan(full / 2),
					"releasing the duck must start from the ducked gain, not jump back");
				for (var i = 1; i < up.Count; i++)
					Assert.GreaterOrEqual(up[i], up[i - 1], "the release fade must be monotonic");
				Assert.That(up[fadeSamples], Is.EqualTo(full).Within(1),
					"the release must restore full gain after 0.5s");
				Assert.AreEqual(full, up[up.Count - 1]);
			}
			finally
			{
				player.Dispose();
				scheduler.Dispose();
			}
		}
	}
}
