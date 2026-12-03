using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TS3AudioBot.Audio;
using TS3AudioBot.Config;
using TSLib.Audio;
using TSLib.Scheduler;

namespace TS3ABotUnitTests
{
	/// <summary>
	/// Regression cover for the music wrapper being re-attached after a stop.
	///
	/// Stop() detaches MusicVolume.Inner so a disposed producer cannot keep feeding
	/// the mix, but leaves CurrentPlayerSource set. Non-ICY playback always reuses
	/// the same FfmpegProducer instance, so re-playing right after a stop saw
	/// oldSource == source and skipped the re-attach. The symptom was silent:
	/// MusicVolumeProducer.Read returned 0, the reader loop returned immediately,
	/// ffmpeg filled its stdout pipe and blocked on write, and the position froze
	/// at 0:00 while the bot still reported "playing".
	/// </summary>
	[TestFixture]
	public class PlayerSourceAttachTests
	{
		private sealed class FakeSource : IPlayerSource
		{
			public event EventHandler OnSongEnd;
			public event EventHandler<SongInfoChanged> OnSongUpdated;

			public bool Disposed;

			public TimeSpan? Length => TimeSpan.FromMinutes(1);
			public TimeSpan? Position => TimeSpan.Zero;

			public int Read(byte[] buffer, int offset, int length, out Meta meta)
			{
				meta = null;
				return 0; // never actually pulled: the assertions are about wiring
			}

			public Task Seek(TimeSpan position) => Task.CompletedTask;

			public void Dispose()
			{
				Disposed = true;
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

		[Test]
		public void PlayingAfterStopReattachesTheSameSource()
		{
			var player = MakePlayer(out var scheduler);
			try
			{
				var source = new FakeSource();

				player.Play(source);
				Assert.That(player.MusicVolume.Inner, Is.SameAs(source), "first play must attach");

				player.Stop();
				Assert.That(player.MusicVolume.Inner, Is.Null, "stop must detach, so a disposed source is not read");

				// The bug: the same instance is reused, so a reference-equality guard
				// around the re-attach silently skipped it.
				player.Play(source);
				Assert.That(player.MusicVolume.Inner, Is.SameAs(source),
					"re-playing the same source after a stop must re-attach it");
			}
			finally
			{
				player.Dispose();
				scheduler.Dispose();
			}
		}

		[Test]
		public void SwitchingToAnotherSourceAttachesTheNewOne()
		{
			var player = MakePlayer(out var scheduler);
			try
			{
				var first = new FakeSource();
				var second = new FakeSource();

				player.Play(first);
				player.Play(second);

				Assert.That(player.MusicVolume.Inner, Is.SameAs(second));
				Assert.That(player.CurrentPlayerSource, Is.SameAs(second));
			}
			finally
			{
				player.Dispose();
				scheduler.Dispose();
			}
		}
	}
}
