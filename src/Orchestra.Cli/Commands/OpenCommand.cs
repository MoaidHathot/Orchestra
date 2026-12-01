using System.ComponentModel;
using Orchestra.Cli.Hosting;
using Orchestra.Portal;
using Spectre.Console.Cli;

namespace Orchestra.Cli.Commands;

public sealed class OpenSettings : CommandSettings
{
	[CommandOption("--config <FILE>"), Description("Use this orchestra.json instead of config discovery.")]
	public string? Config { get; set; }
	[CommandOption("--browser"), Description("Use the default browser instead of a standalone app window.")]
	public bool Browser { get; set; }
	[CommandOption("--print-url"), Description("Start or reconnect, print the URL, and do not open a window.")]
	public bool PrintUrl { get; set; }
	[CommandOption("--stop"), Description("Gracefully stop the background Portal for this config and its services.")]
	public bool Stop { get; set; }
	[CommandOption("--install-shortcut"), Description("Create an Orchestra shortcut for this configuration in the user's applications menu.")]
	public bool InstallShortcut { get; set; }
	[CommandOption("--shortcut-dir <DIR>"), Description("Destination directory for --install-shortcut.")]
	public string? ShortcutDirectory { get; set; }
	[CommandOption("--timeout <SECONDS>"), Description("Maximum time to wait for startup or shutdown (default: 180)."), DefaultValue(180)]
	public int Timeout { get; set; } = 180;
}

public sealed class OpenCommand : AsyncCommand<OpenSettings>
{
	public override async Task<int> ExecuteAsync(CommandContext context, OpenSettings settings)
	{
		if (settings.Timeout is < 1 or > 3600) throw new ArgumentException("--timeout must be between 1 and 3600 seconds.");
		if (new[] { settings.Stop, settings.InstallShortcut, settings.PrintUrl, settings.Browser }.Count(v => v) > 1 ||
			(settings.ShortcutDirectory is not null && !settings.InstallShortcut)) throw new ArgumentException("Incompatible orchestra open options. See 'orchestra open --help'.");
		var profile = settings.Config is null ? PortalProfile.Current() : new PortalProfile(settings.Config);
		if (settings.Config is not null && !File.Exists(profile.ConfigPath)) throw new FileNotFoundException("Configuration file not found.", profile.ConfigPath);
		if (settings.InstallShortcut)
		{
			Console.WriteLine(PortalShortcut.Install(profile, settings.ShortcutDirectory)); return 0;
		}
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(settings.Timeout));
		try
		{
			var instance = await PortalLauncher.OpenAsync(profile, settings.Stop, deadline.Token);
			if (settings.Stop) { Console.WriteLine(instance is null ? "No background Portal is running for this configuration." : "Background Portal stopped."); return 0; }
			var url = instance?.Url ?? throw new InvalidOperationException("The Portal has no browsable loopback address.");
			if (settings.PrintUrl) { Console.WriteLine(url); return 0; }
			if (!settings.Browser) { await AppWindow.OpenAsync(profile, instance!, deadline.Token); return 0; }
			if (await BrowserLauncher.OpenPortalAsync(profile, instance!, deadline.Token)) return 0;
			Console.Error.WriteLine($"Could not open a window. Orchestra is running at {url}"); return 1;
		}
		catch (OperationCanceledException) when (deadline.IsCancellationRequested)
		{
			Console.Error.WriteLine($"Timed out waiting for the Portal. Check {profile.StartupLog}; run 'orchestra open' to reconnect or 'orchestra open --stop' to stop its background host."); return 1;
		}
	}
}
