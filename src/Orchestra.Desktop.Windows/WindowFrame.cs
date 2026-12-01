using System.Runtime.InteropServices;

namespace Orchestra.Desktop.Windows;

/// <summary>Style the system-drawn frame without replacing Windows caption buttons, resize borders or Snap Layouts.</summary>
internal static class WindowFrame
{
	// COLORREF is 0x00BBGGRR. Use the same palette as the Portal's app and companion tab bar.
	private const int Caption = 0x221b16; // #161b22
	private const int ActiveBorder = 0x584f48, InactiveBorder = 0x3d3630; // #484f58 / #30363d
	private const int Text = 0xf3ede6, MutedText = 0x9e948b; // #e6edf3 / #8b949e
	private const int SystemDefault = -1; // DWMWA_COLOR_DEFAULT
	internal static Color Canvas => SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(0x0d, 0x11, 0x17);

	internal static void Apply(nint window, bool active)
	{
		if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return;
		var system = SystemInformation.HighContrast;
		Set(20, system ? 0 : 1); // DWMWA_USE_IMMERSIVE_DARK_MODE
		if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
		Set(33, system ? 0 : 2); // DWMWCP_ROUND; the compositor still handles maximized/snapped windows
		Set(34, system ? SystemDefault : active ? ActiveBorder : InactiveBorder);
		Set(35, system ? SystemDefault : Caption);
		Set(36, system ? SystemDefault : active ? Text : MutedText);
		void Set(int attribute, int value) => DwmSetWindowAttribute(window, attribute, ref value, sizeof(int));
	}
	[DllImport("dwmapi.dll", ExactSpelling = true)]
	private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
