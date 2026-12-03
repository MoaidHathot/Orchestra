using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Orchestra.Desktop.Windows;

internal static class Program
{
	[STAThread]
	private static int Main(string[] args)
	{
		if (args is ["--inbox-notification", var config, var kind]) return InboxToast.Send(config, kind);
		if (args.Length is not (3 or 4) || !Uri.TryCreate(args[0], UriKind.Absolute, out var origin) ||
			!origin.IsLoopback || origin.Scheme is not ("http" or "https")) return 1;
		Uri? launch = null;
		if (args.Length == 4 && (!Uri.TryCreate(args[3], UriKind.Absolute, out launch) || !launch.IsFile || launch.IsUnc)) return 1;
		ApplicationConfiguration.Initialize();
		using var window = new PortalWindow(origin, args[1], args[2], launch);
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
	private bool _active;
	private bool _reviewInbox;
	internal int ExitCode { get; private set; }

	internal PortalWindow(Uri origin, string storage, string icon, Uri? launch)
	{
		_origin = origin;
		BackColor = _view.DefaultBackgroundColor = WindowFrame.Canvas;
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
					if (launch != null && e.Uri == launch.AbsoluteUri) { launch = null; return; }
					if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.GetLeftPart(UriPartial.Authority) == _origin.GetLeftPart(UriPartial.Authority)) return;
					e.Cancel = true; if (e.IsUserInitiated) Browse(e.Uri);
				};
				web.NavigationCompleted += async (_, e) => { if (e.IsSuccess) await ReviewWhenReadyAsync(); };
				web.Navigate((launch ?? _origin).AbsoluteUri);
				_ready = true; Console.WriteLine("ready");
				if (_closeBeforeReady) Close();
				await ReadControllerAsync();
			}
			catch (Exception ex) when (!IsDisposed) { Console.Error.WriteLine(ex.Message); ExitCode = 1; Finish(); }
		};
	}
	protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); WindowFrame.Apply(Handle, _active); }
	protected override void OnActivated(EventArgs e) { base.OnActivated(e); _active = true; WindowFrame.Apply(Handle, true); }
	protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); _active = false; if (IsHandleCreated) WindowFrame.Apply(Handle, false); }
	protected override void WndProc(ref Message m)
	{
		base.WndProc(ref m);
		if (m.Msg is 0x031a or 0x001a && IsHandleCreated) // WM_THEMECHANGED / WM_SETTINGCHANGE, including high contrast
		{
			WindowFrame.Apply(Handle, _active);
			if (_view is { IsDisposed: false }) BackColor = _view.DefaultBackgroundColor = WindowFrame.Canvas;
		}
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
			if (line is "focus" or "inbox")
			{
				if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
				Activate();
				if (line == "inbox") { _reviewInbox = true; await ReviewWhenReadyAsync(); }
			}
			else if (line.StartsWith("prompt ") && _asking && JsonSerializer.Deserialize<DesktopCloseOptions>(line[7..]) is { } offer) Prompt(offer);
		}
	}
	private async Task ReviewWhenReadyAsync()
	{
		if (!_reviewInbox || _view.CoreWebView2 is not { } web || !Uri.TryCreate(web.Source, UriKind.Absolute, out var u) ||
		    u.GetLeftPart(UriPartial.Authority) != _origin.GetLeftPart(UriPartial.Authority) || u.AbsolutePath != "/") return;
		// Only navigate the top-level dashboard. A click cannot authorize or start a sign-in.
		_reviewInbox = false;
		try { await web.ExecuteScriptAsync("location.hash = 'authentication-inbox'"); } catch (Exception) when (IsDisposed || Disposing) { }
	}
	private void Prompt(DesktopCloseOptions offer)
	{
		Text = WindowTitle;
		var disconnect = new TaskDialogButton("Disconnect");
		var stop = new TaskDialogButton("Stop Orchestra and close") { Enabled = offer.CanStop };
		var force = new TaskDialogButton("Force stop…");
		var page = new TaskDialogPage { Caption = "Close Orchestra", Heading = "Close this window?", Text =
			"Disconnect closes only this window.\n\n" + offer.Detail,
			AllowCancel = true, DefaultButton = disconnect };
		page.Buttons.Add(disconnect); page.Buttons.Add(stop);
		if (offer.CanForce) page.Buttons.Add(force);
		page.Buttons.Add(TaskDialogButton.Cancel);
		var choice = TaskDialog.ShowDialog(this, page);
		if (choice == disconnect) { Console.WriteLine("disconnect"); Finish(); }
		else if (choice == stop && offer.CanStop) { Text = "Stopping Orchestra…"; Console.WriteLine("stop"); }
		else if (choice == force && offer.CanForce && ConfirmForce()) { Text = "Stopping Orchestra…"; Console.WriteLine("force"); }
		else { _asking = false; Console.WriteLine("cancel"); }
	}
	private bool ConfirmForce()
	{
		var kill = new TaskDialogButton("Force stop and close");
		var page = new TaskDialogPage { Caption = "Force stop Orchestra", Heading = "End the connected Portal immediately?", Icon = TaskDialogIcon.Warning,
			Text = $"This ends the Portal at {_origin.GetLeftPart(UriPartial.Authority)} and its remaining child processes without waiting for cleanup. Active work may be lost.",
			AllowCancel = true, DefaultButton = TaskDialogButton.Cancel };
		page.Buttons.Add(TaskDialogButton.Cancel); page.Buttons.Add(kill);
		return TaskDialog.ShowDialog(this, page) == kill;
	}
}
