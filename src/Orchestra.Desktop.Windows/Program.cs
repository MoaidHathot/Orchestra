using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Orchestra.Desktop.Windows;

internal static class Program
{
	[STAThread]
	private static int Main(string[] args)
	{
		if (args is not [var address, var storage, var icon] || !Uri.TryCreate(address, UriKind.Absolute, out var origin) ||
			!origin.IsLoopback || origin.Scheme is not ("http" or "https")) return 1;
		ApplicationConfiguration.Initialize();
		using var window = new PortalWindow(origin, storage, icon);
		Application.Run(window);
		return window.ExitCode;
	}
}

/// <summary>Only the native title bar and dialog speak to the local controller. No web-to-native message handler.</summary>
internal sealed class PortalWindow : Form
{
	private readonly Uri _origin;
	private readonly WebView2 _view = new() { Dock = DockStyle.Fill };
	private bool _ready, _asking, _exit, _closeBeforeReady;
	internal int ExitCode { get; private set; }

	internal PortalWindow(Uri origin, string storage, string icon)
	{
		_origin = origin;
		Text = WindowTitle; Icon = new Icon(icon); Size = new Size(1200, 800);
		StartPosition = FormStartPosition.CenterScreen;
		_view.CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = storage };
		Controls.Add(_view);
		Shown += async (_, _) =>
		{
			try
			{
				await _view.EnsureCoreWebView2Async();
				if (IsDisposed) return;
				var web = _view.CoreWebView2;
				web.Settings.AreHostObjectsAllowed = false; web.Settings.IsWebMessageEnabled = false;
				web.NewWindowRequested += (_, e) => { e.Handled = true; if (e.IsUserInitiated) Browse(e.Uri); };
				web.NavigationStarting += (_, e) =>
				{
					if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.GetLeftPart(UriPartial.Authority) == _origin.GetLeftPart(UriPartial.Authority)) return;
					e.Cancel = true; if (e.IsUserInitiated) Browse(e.Uri);
				};
				web.Navigate(_origin.AbsoluteUri);
				_ready = true; Console.WriteLine("ready");
				if (_closeBeforeReady) Close();
				await ReadControllerAsync();
			}
			catch (Exception ex) when (!IsDisposed) { Console.Error.WriteLine(ex.Message); ExitCode = 1; Finish(); }
		};
	}
	private static void Browse(string address)
	{
		if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return;
		try { using var browser = Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
		catch (System.ComponentModel.Win32Exception ex) { MessageBox.Show(ex.Message, "Open in browser"); }
	}
	protected override void OnFormClosing(FormClosingEventArgs e)
	{
		base.OnFormClosing(e);
		if (_exit || e.CloseReason == CloseReason.WindowsShutDown) return;
		e.Cancel = true;
		if (!_ready) { _closeBeforeReady = true; return; }
		if (_asking) return;
		_asking = true; Console.WriteLine("close");
	}
	private void Finish() { _exit = true; Close(); }
	private string WindowTitle => $"Orchestra — {_origin.Authority}";
	private async Task ReadControllerAsync()
	{
		// Console.In is a synchronized TextReader: even ReadLineAsync can block the UI thread.
		while (!IsDisposed && !_exit)
		{
			var line = await Task.Run(Console.ReadLine);
			if (IsDisposed) return;
			if (line is null or "closed") { Finish(); return; }
			if (line == "focus") { if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Activate(); }
			else if (line.StartsWith("prompt ") && _asking) Prompt(line[7..]);
			else if (line.StartsWith("error "))
			{
				Text = WindowTitle; MessageBox.Show(this, line[6..], "Could not confirm shutdown", MessageBoxButtons.OK, MessageBoxIcon.Warning); _asking = false;
			}
		}
	}
	private void Prompt(string status)
	{
		var disconnect = new TaskDialogButton("Disconnect");
		var stop = new TaskDialogButton("Stop Orchestra and close") { Enabled = status != "unavailable" };
		var page = new TaskDialogPage { Caption = "Close Orchestra", Heading = "Close this window?", Text =
			"Disconnect leaves Orchestra and its services running.\n\n" + (status == "unavailable" ? "This window cannot stop the original Portal. You can still disconnect." :
			$"Stopping Orchestra interrupts active workflows, shuts down its managed services, and disconnects other windows. Running workflows: {status}."),
			AllowCancel = true, DefaultButton = disconnect };
		page.Buttons.Add(disconnect); page.Buttons.Add(stop); page.Buttons.Add(TaskDialogButton.Cancel);
		var choice = TaskDialog.ShowDialog(this, page);
		if (choice == disconnect) { Console.WriteLine("disconnect"); Finish(); }
		else if (choice == stop && stop.Enabled) { Text = "Stopping Orchestra…"; Console.WriteLine("stop"); }
		else { _asking = false; Console.WriteLine("cancel"); }
	}
}
