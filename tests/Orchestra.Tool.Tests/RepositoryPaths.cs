namespace Orchestra.Tool.Tests;

internal static class RepositoryPaths
{
	internal static string RepoRoot()
	{
		for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
		{
			if (File.Exists(Path.Combine(dir.FullName, "OrchestrationEngine.slnx")))
				return dir.FullName;
		}

		throw new InvalidOperationException("test must run inside the Orchestra repository");
	}
}
