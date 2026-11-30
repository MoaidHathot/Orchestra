using System.Reflection;
using System.Runtime.InteropServices;
using FluentAssertions;
using Orchestra.Copilot;
using Xunit;

namespace Orchestra.Copilot.Tests;

/// <summary>
/// Unit tests for <see cref="CopilotCliBootstrap"/> -- the lazy first-run downloader that
/// replaced the SDK's build-time auto-bundle for dotnet-tool distribution.
///
/// We exercise the pure (no-I/O) parts directly. The download path itself is integration-
/// only territory (depends on the public npm registry) and is exercised end-to-end by
/// `dotnet pack` smoke tests and by the user's first `orchestra run` against a registry
/// that lacks a bundled binary.
/// </summary>
[Collection("copilot-bootstrap-static")] // The override tests temporarily change the process environment.
public class CopilotCliBootstrapTests
{
	[Fact]
	public void CopilotCliVersion_Matches_Microsoft_Copilot_SDK_Props()
	{
		// The bootstrap hardcodes the CLI version to download. The SDK ships the same
		// version in its build .props ($(CopilotCliVersion)). If we drift, the bootstrap
		// downloads a binary that doesn't match what the SDK was built against -- subtle
		// protocol-version mismatches at runtime.
		//
		// Find the SDK's .props file by walking up from our test assembly to the repo
		// root and querying the user's nuget cache. This is brittle but deterministic
		// for in-repo CI builds; tolerate the file not existing on packed test scenarios.
		var sdkPropsPath = TryLocateSdkPropsFile();
		if (sdkPropsPath is null)
		{
			// In environments where the SDK package isn't cached (rare; CI restores it
			// before tests run), skip the cross-check rather than fail spuriously.
			return;
		}

		var sdkVersion = ExtractCopilotCliVersion(sdkPropsPath);
		sdkVersion.Should().NotBeNullOrWhiteSpace("the SDK .props must define $(CopilotCliVersion)");
		CopilotCliBootstrap.CopilotCliVersion.Should().Be(sdkVersion,
			"the bootstrap's hardcoded CLI version must match what the SDK is built against. " +
			"After bumping Microsoft.Copilot.SDK in Directory.Packages.props, also bump " +
			"CopilotCliBootstrap.CopilotCliVersion to the new $(CopilotCliVersion) value.");
	}

	[Fact]
	public void ResolveHostPlatform_ReturnsCurrentOsAndArch()
	{
		// We can't pin a concrete RID since the test runs cross-platform, but we can
		// verify the shape and consistency of the resolver.
		var resolve = typeof(CopilotCliBootstrap).GetMethod("ResolveHostPlatform",
			BindingFlags.NonPublic | BindingFlags.Static);
		resolve.Should().NotBeNull();

		var result = ((string Rid, string NpmPlatform, string BinaryName))resolve!.Invoke(null, null)!;

		result.Rid.Should().MatchRegex("^(win|linux|osx)-(x64|arm64)$",
			"RID must be one of the six supported (OS, arch) pairs");
		result.NpmPlatform.Should().MatchRegex("^(win32|linux|darwin)-(x64|arm64)$");
		result.BinaryName.Should().BeOneOf("copilot", "copilot.exe");

		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
		{
			result.Rid.Should().StartWith("win-");
			result.NpmPlatform.Should().StartWith("win32-");
			result.BinaryName.Should().Be("copilot.exe");
		}
		else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
		{
			result.Rid.Should().StartWith("osx-");
			result.NpmPlatform.Should().StartWith("darwin-");
			result.BinaryName.Should().Be("copilot");
		}
		else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
		{
			result.Rid.Should().StartWith("linux-");
			result.NpmPlatform.Should().StartWith("linux-");
			result.BinaryName.Should().Be("copilot");
		}
	}

	[Fact]
	public void BundledSdkRuntime_IsUsableForSessionsButNotForCliCommands()
	{
		var directory = Directory.CreateTempSubdirectory("orchestra-sdk-bundle-");
		try
		{
			var (_, _, binaryName) = CopilotCliBootstrap.ResolveHostPlatform();
			var cli = Path.Combine(directory.FullName, binaryName);
			var wrapper = Path.Combine(directory.FullName, "copilot-runtime" + Path.GetExtension(binaryName));
			File.WriteAllText(cli, "");
			File.WriteAllText(wrapper, "");
			string? Find(bool allowRuntime) => CopilotCliBootstrap.FindBundledExecutable(directory.FullName, binaryName, allowRuntime);

			Find(true).Should().BeNull("the wrapper cannot run without its adjacent runtime.node");
			File.WriteAllText(Path.Combine(directory.FullName, "runtime.node"), "");
			Find(true).Should().Be(wrapper);
			Find(false).Should().BeNull("the SDK's copilot alias is not an interactive CLI");

			File.WriteAllText(Path.Combine(directory.FullName, ".copilot-explicit-cli"), "explicit");
			Find(true).Should().Be(cli);
			Find(false).Should().Be(cli);
		}
		finally { directory.Delete(recursive: true); }
	}

	[Fact]
	public void GetCacheDir_ContainsRidAndVersion()
	{
		// The cache path must include both the RID and the version so two different
		// CLI versions (or two different RIDs from the same multi-arch dev machine)
		// don't clobber each other on disk.
		var get = typeof(CopilotCliBootstrap).GetMethod("GetCacheDir",
			BindingFlags.NonPublic | BindingFlags.Static);
		get.Should().NotBeNull();

		var dir = (string)get!.Invoke(null, new object[] { "linux-x64", "9.9.9-test" })!;

		dir.Should().Contain("Orchestra");
		dir.Should().Contain("copilot-cli");
		dir.Should().Contain("9.9.9-test");
		dir.Should().Contain("linux-x64");
	}

	[Fact]
	public async Task EnsureAsync_RespectsExplicitCliPathOverride()
	{
		// The override env var must short-circuit the entire bootstrap so users with a
		// pre-installed `npm i -g @github/copilot` can point at it without any download.
		const string sentinelPath = "/some/preinstalled/copilot";
		var prior = Environment.GetEnvironmentVariable(CopilotCliBootstrap.ExplicitCliPathEnvVar);
		try
		{
			Environment.SetEnvironmentVariable(CopilotCliBootstrap.ExplicitCliPathEnvVar, sentinelPath);

			var result = await CopilotCliBootstrap.EnsureAsync();

			result.Should().Be(sentinelPath,
				"the override must be returned verbatim, even though the path doesn't actually exist on disk -- validation is the SDK's job");
		}
		finally
		{
			Environment.SetEnvironmentVariable(CopilotCliBootstrap.ExplicitCliPathEnvVar, prior);
		}
	}

	[Fact]
	public async Task EnsureAsync_OverrideTrimsWhitespace()
	{
		// Defensive: shells sometimes leak trailing whitespace into env vars.
		const string padded = "   /padded/copilot.exe   ";
		var prior = Environment.GetEnvironmentVariable(CopilotCliBootstrap.ExplicitCliPathEnvVar);
		try
		{
			Environment.SetEnvironmentVariable(CopilotCliBootstrap.ExplicitCliPathEnvVar, padded);

			var result = await CopilotCliBootstrap.EnsureAsync();

			result.Should().Be("/padded/copilot.exe");
		}
		finally
		{
			Environment.SetEnvironmentVariable(CopilotCliBootstrap.ExplicitCliPathEnvVar, prior);
		}
	}

	private static string? TryLocateSdkPropsFile()
	{
		// The SDK's .props file is at:
		//   <userprofile>/.nuget/packages/microsoft.copilot.sdk/<version>/build/Microsoft.Copilot.SDK.props
		var nugetRoot = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
			".nuget", "packages", "microsoft.copilot.sdk");
		if (!Directory.Exists(nugetRoot)) return null;

		// Resolve the EXACT version the build references from Directory.Packages.props. The
		// nuget cache routinely holds several SDK versions (including prereleases like
		// "1.0.0-beta.2"); naively taking the lexicographically-highest directory picks the
		// wrong one — ordinal order ranks "1.0.0-beta.2" ABOVE the pinned release "1.0.0",
		// whose $(CopilotCliVersion) is what the bootstrap actually downloads.
		string? versionDir = null;
		var pinnedVersion = TryGetPinnedSdkVersion();
		if (pinnedVersion is not null)
		{
			var candidate = Path.Combine(nugetRoot, pinnedVersion);
			if (Directory.Exists(candidate)) versionDir = candidate;
		}

		// Fallback when the pinned version can't be resolved (e.g. packed test scenarios):
		// prefer the highest STABLE (non-prerelease) directory so a stale cached prerelease
		// never wins over a matching release.
		if (versionDir is null)
		{
			var dirs = Directory.EnumerateDirectories(nugetRoot).ToList();
			versionDir = dirs
				.Where(d => !Path.GetFileName(d).Contains('-', StringComparison.Ordinal))
				.OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
				.FirstOrDefault()
				?? dirs.OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).FirstOrDefault();
		}
		if (versionDir is null) return null;

		var propsPath = Path.Combine(versionDir, "build", "Microsoft.Copilot.SDK.props");
		return File.Exists(propsPath) ? propsPath : null;
	}

	/// <summary>
	/// Walks up from the test's base directory to find <c>Directory.Packages.props</c> and reads
	/// the centrally-managed <c>Microsoft.Copilot.SDK</c> version. Returns null if it can't be found.
	/// </summary>
	private static string? TryGetPinnedSdkVersion()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir is not null)
		{
			var propsPath = Path.Combine(dir.FullName, "Directory.Packages.props");
			if (File.Exists(propsPath))
			{
				var match = System.Text.RegularExpressions.Regex.Match(
					File.ReadAllText(propsPath),
					"<PackageVersion\\s+Include=\"Microsoft\\.Copilot\\.SDK\"\\s+Version=\"([^\"]+)\"");
				return match.Success ? match.Groups[1].Value.Trim() : null;
			}
			dir = dir.Parent;
		}
		return null;
	}

	private static string? ExtractCopilotCliVersion(string propsPath)
	{
		var content = File.ReadAllText(propsPath);
		// Cheap parse -- the SDK .props is a hand-authored single-line element.
		var match = System.Text.RegularExpressions.Regex.Match(
			content,
			@"<CopilotCliVersion>([^<]+)</CopilotCliVersion>");
		return match.Success ? match.Groups[1].Value.Trim() : null;
	}
}
