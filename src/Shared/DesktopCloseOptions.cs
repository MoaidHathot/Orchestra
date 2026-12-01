namespace Orchestra;

/// <summary>Trusted controller-to-native-dialog payload, never exposed to browser content.</summary>
internal sealed record DesktopCloseOptions(bool CanStop, bool CanForce, string Detail);
