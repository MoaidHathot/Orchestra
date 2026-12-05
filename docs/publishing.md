---
layout: default
title: Publishing Orchestra
---

# Publishing Orchestra to NuGet.org

As the repository's sole writer, push a new version in `Version.props` directly to the protected `main` branch of `MoaidHathot/Orchestra`. No PR or tag is required. A push that leaves `Version.props` unchanged does not start the Release workflow.

## One-time setup

1. **GitHub branch protection (configured):** The active [Protect main ruleset](https://github.com/MoaidHathot/Orchestra/rules/28812914) blocks force-pushes and deletions while allowing ordinary pushes. Keep write access restricted to the release maintainer: anyone able to change `main` can change the release workflow. The workflow skips unprotected refs.
2. **[GitHub → Settings → Environments](https://github.com/MoaidHathot/Orchestra/settings/environments):** The `nuget-production` environment allows only the **branch** `main`, with no tag rules. Under its **Environment variables**, add `NUGET_USER` with the **NuGet.org profile username of the person who creates the policy** (not an email or the organization's name). This username is not an API key.
3. **[NuGet.org → Trusted Publishing](https://www.nuget.org/account/trustedpublishing):** Sign in as someone authorized to publish `Orchestra` and create a **GitHub Actions** policy. Use these values:

   | Field | Value |
   |---|---|
   | Policy name | `Orchestra-main` (a descriptive name) |
   | Package owner | The NuGet account or organization that owns `Orchestra` |
   | Repository owner | `MoaidHathot` |
   | Repository | `Orchestra` |
   | Workflow file | `release.yml` (filename only) |
   | Environment | `nuget-production` (must not be blank) |
   | Scope | Push **new versions of existing packages** only |
   | Package ID / glob | `Orchestra` (exactly; no wildcard) |

4. **Retire the old publishing route.** Revoke any [NuGet API keys](https://www.nuget.org/account/apikeys) that can push `Orchestra`, remove any `NUGET_API_KEY` Actions secret available to this repository, and remove other publishing policies for this package if they are no longer needed. Creating an OIDC policy does **not** invalidate other credentials. NuGet package owners and GitHub administrators still control ownership and policy settings.

## Release and retry

- On `main`, set `Version.props` to a **new, unpublished** version, commit it, and run `git push origin main`. Tag pushes, PR events, forks, issues, and manual dispatches cannot start a publishing job.
- Watch **[Actions → Release](https://github.com/MoaidHathot/Orchestra/actions/workflows/release.yml)**. A read-only job builds, tests, and smoke-tests a fresh install from the packed file. A separate job downloads that run's artifact and exchanges GitHub's identity token for a temporary NuGet key. It runs no repository or package code. After a successful push, a third job creates the GitHub Release for the same commit.
- If setup or publishing fails, fix the cause and **re-run failed jobs** on the original `main` push. If only GitHub Release creation failed, re-run that job; the NuGet version is already immutable. A duplicate NuGet version is reported as an error rather than being treated as this run's successful publish.

For a local feed, run `./pack.ps1 -Push -LocalFeed <existing-folder>`. Local builds do not need NuGet.org credentials. See [NuGet Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) for policy activation and troubleshooting.
