namespace Orchestra.ProcessHost;

public sealed class ServiceUi
{
	public string Url { get; init; } = "";
	public string? Title { get; init; }
	public string OpenIn { get; init; } = "workspace";

	internal CompanionApp Describe(string name)
	{
		// These values are deliberately public browser metadata. Never derive them from a
		// process command line, its environment, stdout, or a token-bearing health URL.
		if (string.IsNullOrWhiteSpace(Url) || !Uri.TryCreate(Url, UriKind.Absolute, out var u) ||
			!u.IsWellFormedOriginalString() || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) ||
			u.UserInfo.Length != 0 || Url.Contains('@') || u.Query.Length != 0 || u.Fragment.Length != 0 ||
			u.Host is "0.0.0.0" or "[::]" || Url.Contains('\\') || Url.Any(char.IsControl))
			throw new ArgumentException($"Service '{name}': ui.url must be a browsable, absolute HTTP(S) URL without credentials, query or fragment.");
		if (OpenIn is not ("workspace" or "external"))
			throw new ArgumentException($"Service '{name}': ui.openIn must be 'workspace' or 'external'.");
		var title = (Title ?? name).Trim();
		if (title.Length is 0 or > 100 || title.Any(char.IsControl))
			throw new ArgumentException($"Service '{name}': ui.title must contain 1–100 printable characters.");
		return new(name, title, u.AbsoluteUri, OpenIn, "unavailable");
	}
}

public sealed record CompanionApp(string Id, string Title, string Url, string OpenIn, string State);
