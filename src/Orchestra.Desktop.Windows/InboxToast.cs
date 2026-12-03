using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Orchestra.Desktop.Windows;

/// <summary>One short-lived delivery; Windows owns the toast and its activation after this process exits.</summary>
internal static class InboxToast
{
	internal static int Send(string config, string kind)
	{
		if (!Path.IsPathFullyQualified(config) || config.Any(char.IsControl) || config.Contains('"')) return 1;
		var message = kind switch {
			"test" => ("Orchestra test notification", "Desktop alerts are working. Select this notification to open the inbox."),
			"approval" => ("Approval needed", "A workflow is waiting for permission. Open the Orchestra inbox to review it."),
			"sign-in" => ("Sign-in needed", "A workflow is waiting for you to sign in. Open the Orchestra inbox to continue."),
			"failure" => ("Authentication needs attention", "Open the Orchestra inbox and check Activity for the outcome."),
			_ => default
		};
		if (message.Item1 is null) return 1;
		try
		{
			var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(config).ToUpperInvariant())))[..16];
			var app = "Orchestra.Inbox." + id; var scheme = "orchestra-inbox-" + id;
			var payload = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
			var cli = Path.Combine(payload, "Orchestra.Cli.dll");
			var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
			if (!File.Exists(cli) || !File.Exists(dotnet)) return 3;
			using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{app}"))
			{
				key.SetValue("DisplayName", "Orchestra"); key.SetValue("IconUri", Path.Combine(payload, "wwwroot", "icons", "orchestra-192.png"));
			}
			// The protocol accepts no URI arguments. Both the profile and review-only verb are fixed locally.
			using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{scheme}"))
			{
				key.SetValue("", "URL:Orchestra authentication inbox"); key.SetValue("URL Protocol", "");
				using var command = key.CreateSubKey(@"shell\open\command");
				command.SetValue("", $"\"{dotnet}\" \"{cli}\" __review-inbox \"{Path.GetFullPath(config)}\"");
			}
			var notifier = ToastNotificationManager.CreateToastNotifier(app);
			// An unpackaged sender may not have a notification settings record until its first Show.
			// Windows returns ERROR_NOT_FOUND from Setting in that case; other errors are real failures.
			try { if (notifier.Setting != NotificationSetting.Enabled) return 2; }
			catch (Exception ex) when (ex.HResult == unchecked((int)0x80070490)) { }
			var xml = new XmlDocument();
			xml.LoadXml(new XElement("toast", new XAttribute("activationType", "protocol"), new XAttribute("launch", scheme + ":review"),
				new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
					new XElement("text", message.Item1), new XElement("text", message.Item2)))).ToString());
			notifier.Show(new ToastNotification(xml) { ExpirationTime = DateTimeOffset.Now.AddMinutes(10) });
			return 0;
		}
		catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or InvalidOperationException or ArgumentException or System.Security.SecurityException) { return ex.HResult == 0 ? 1 : ex.HResult; }
	}
}
