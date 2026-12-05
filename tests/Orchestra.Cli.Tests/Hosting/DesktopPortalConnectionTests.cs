using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Orchestra.Cli.Hosting;
using Orchestra.Portal;
using Xunit;

namespace Orchestra.Cli.Tests.Hosting;

public class DesktopPortalConnectionTests
{
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task LegacyStopRequiresTheActualPipeServer_NotAClaimedOrRecycledPid(bool reportTruePid)
	{
		var dir = Directory.CreateTempSubdirectory("orchestra-peer-");
		var profile = new PortalProfile(Path.Combine(dir.FullName, "orchestra.json"), dir.FullName); profile.EnsureDirectory();
		var start = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true };
		start.ArgumentList.Add("-e"); start.ArgumentList.Add("setInterval(()=>{},10000)");
		using var unrelated = Process.Start(start)!;
		using var end = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var old = new PortalInstanceInfo(reportTruePid ? Environment.ProcessId : unrelated.Id, "ready", "http://127.0.0.1:5182", true);
		var commands = new ConcurrentQueue<byte>();
		var listening = Channel.CreateUnbounded<bool>();
		async Task<T> WhenListening<T>(Func<Task<T>> exchange)
		{
			await listening.Reader.ReadAsync(end.Token);
			return await exchange();
		}
		async Task ServeAsync()
		{
			try
			{
				while (!end.IsCancellationRequested)
				{
					using var pipe = new NamedPipeServerStream(profile.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
					var cmd = new byte[1];
					try
					{
						var accept = pipe.WaitForConnectionAsync(end.Token);
						listening.Writer.TryWrite(true);
						await accept;
						if (await pipe.ReadAsync(cmd, end.Token) == 0) continue; // rejected before writing
						commands.Enqueue(cmd[0]);
						// Exactly the old wire shape: no InstanceId or running count.
						var json = JsonSerializer.SerializeToUtf8Bytes(new { old.Pid, State = cmd[0] == 2 ? "stopping" : "ready", old.Url, old.Background });
						var len = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(len, json.Length);
						await pipe.WriteAsync(len, end.Token); await pipe.WriteAsync(json, end.Token);
					}
					catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 109 or 232 or 233)
					{ continue; } // A rejected peer may close before the pending accept/read completes.
				}
			}
			catch (OperationCanceledException) when (end.IsCancellationRequested) { }
		}
		var server = ServeAsync();
		try
		{
			// Every probe uses a fresh legacy pipe instance. A rejected peer closes without a
			// request or reply; wait for the server to accept again before issuing the next probe.
			using var window = await WhenListening(() => DesktopPortalConnection.AttachAsync(profile, old, end.Token));
			var offer = await WhenListening(() => window.OptionsAsync(end.Token));
			offer.CanStop.Should().Be(reportTruePid);
			offer.CanForce.Should().Be(reportTruePid && OperatingSystem.IsWindows());
			(await WhenListening(() => profile.ContactPeerAsync(true, old.Pid, () => false, end.Token))).Should().BeNull("an expired process identity blocks even a matching PID");
			var reply = await WhenListening(() =>
			{
				commands.Should().NotContain((byte)2);
				return profile.ContactPeerAsync(true, old.Pid, () => true, end.Token);
			});
			await listening.Reader.ReadAsync(end.Token); // server has observed the last probe before asserting on the wire
			if (reportTruePid) { reply.Should().NotBeNull(); reply!.State.Should().Be("stopping"); commands.Should().Contain((byte)2); }
			else
			{
				reply.Should().BeNull(); commands.Should().NotContain((byte)2);
				Func<Task> stop = () => window.StopAsync(end.Token), force = () => window.ForceStopAsync(end.Token);
				await stop.Should().ThrowAsync<InvalidOperationException>(); await force.Should().ThrowAsync<InvalidOperationException>();
				unrelated.HasExited.Should().BeFalse();
			}
		}
		finally
		{
			await end.CancelAsync();
			try { await server; }
			finally { if (!unrelated.HasExited) { unrelated.Kill(true); await unrelated.WaitForExitAsync(); } dir.Delete(true); }
		}
	}
}
