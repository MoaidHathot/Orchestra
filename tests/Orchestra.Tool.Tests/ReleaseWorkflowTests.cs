using Xunit;
using YamlDotNet.RepresentationModel;

namespace Orchestra.Tool.Tests;

/// <summary>Keep the NuGet credential boundary intact when release triggers or steps change.</summary>
public class ReleaseWorkflowTests
{
	private static YamlMappingNode Workflow()
	{
		using var reader = File.OpenText(Path.Combine(RepositoryPaths.RepoRoot(), ".github", "workflows", "release.yml"));
		var yaml = new YamlStream();
		yaml.Load(reader);
		return (YamlMappingNode)yaml.Documents.Single().RootNode;
	}

	[Fact]
	public void OnlyProtectedMainVersionPushesAreEligible()
	{
		var workflow = Workflow();
		var trigger = Assert.Single(((YamlMappingNode)workflow["on"]).Children);
		Assert.Equal("push", trigger.Key.ToString());
		Assert.Equal("main", Assert.Single((YamlSequenceNode)trigger.Value["branches"]).ToString());
		Assert.Equal("Version.props", Assert.Single((YamlSequenceNode)trigger.Value["paths"]).ToString());
		Assert.Equal(2, ((YamlMappingNode)trigger.Value).Children.Count);

		var gate = workflow["jobs"]["publish"]["if"].ToString();
		Assert.DoesNotContain("||", gate);
		Assert.Contains("github.ref_protected", gate);
		Assert.Contains("github.repository == 'MoaidHathot/Orchestra'", gate);
		Assert.Contains("github.repository_id == '1151327317'", gate);
	}

	[Fact]
	public void OnlyTheArtifactPublisherCanRequestANuGetCredential()
	{
		var workflow = Workflow();
		Assert.Empty(((YamlMappingNode)workflow["permissions"]).Children);
		var jobs = (YamlMappingNode)workflow["jobs"];
		var oidcJob = Assert.Single(jobs.Children, job =>
			((YamlMappingNode)job.Value["permissions"]).Children.TryGetValue("id-token", out var mode) && mode.ToString() == "write");
		var publish = oidcJob.Value;
		Assert.Equal("nuget-production", publish["environment"].ToString());
		Assert.Equal("package", publish["needs"].ToString());
		Assert.Single(((YamlMappingNode)publish["permissions"]).Children);

		var steps = ((YamlSequenceNode)publish["steps"]).Children.Cast<YamlMappingNode>();
		var actions = steps.Where(s => s.Children.ContainsKey("uses")).ToArray();
		Assert.Equal(["actions/download-artifact", "NuGet/login"], actions.Select(s => s["uses"].ToString().Split('@')[0]).ToArray());
		var download = (YamlMappingNode)actions[0]["with"];
		Assert.Equal("${{ needs.package.outputs.artifact-id }}", download["artifact-ids"].ToString());
		Assert.DoesNotContain("run-id", download.Children.Keys.Select(k => k.ToString()));
		Assert.DoesNotContain("repository", download.Children.Keys.Select(k => k.ToString()));
		Assert.Equal("${{ steps.login.outputs.NUGET_API_KEY }}", steps.Last()["env"]["NUGET_API_KEY"].ToString());
		foreach (var action in jobs.Children.Values.SelectMany(j => ((YamlSequenceNode)j["steps"]).Children)
			.Cast<YamlMappingNode>().Where(s => s.Children.ContainsKey("uses")))
			Assert.Matches("@[0-9a-f]{40}$", action["uses"].ToString());
	}
}
