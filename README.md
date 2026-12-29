# aicheck

[![build](https://github.com/aramtiraturyan/ai-change-check/actions/workflows/build.yml/badge.svg)](https://github.com/aramtiraturyan/ai-change-check/actions/workflows/build.yml)
[![NuGet](https://img.shields.io/nuget/v/AiChangeCheck)](https://www.nuget.org/packages/AiChangeCheck)

An AI agent just changed 25 files. Which parts do you really need to read?

`aicheck` compares your C# code with the last commit and lists the risky changes first:

    3 changed files compared with HEAD (f48ae7435d)

    HIGH (2)
      Authorisation rule changed on OrdersController.Delete
          src/OrdersController.cs:7  [authorization]
          was: [Authorize(Roles = "Admin")]
          now: [Authorize]
      Fewer assertions in OrderTests.Total_is_right: 2 before, 1 now
          tests/OrderTests.cs:3  [weaker-test]
          removed: Assert.True(t > 0);

    MEDIUM (1)
      New catch block hides errors in OrderService.Load
          src/OrderService.cs:9  [hidden-error]
          catches Exception without logging, rethrowing or using it

It runs on your computer, uses no AI, sends no code anywhere and never changes your repository.
The same change always gives the same result.

## Install

You need git and the .NET SDK, version 8 or later. That is only for running the tool: the C# code you check
can target any version, including .NET Framework.

    dotnet tool install --global AiChangeCheck

If a Mac or Linux terminal then says `command not found`, add `~/.dotnet/tools` to your PATH.

## Use

Inside a repository:

    aicheck                              uncommitted changes, including new files
    aicheck --base main                  everything your branch changed since it left main
    aicheck --base HEAD~1                the last commit plus uncommitted changes
    aicheck --fail-on high               exit code 1 when something is High
    aicheck --format json --output r.json

Exit codes: 0 = done, 1 = `--fail-on` level reached, 2 = error.

## What it flags

| Rule | High | Medium | Low |
|---|---|---|---|
| `public-api` | changed or removed public member that is still used | the same, but no certain uses found; only optional parameters added; changed body of a member used 5 or more times | constructor without uses; helpers in test projects |
| `authorization` | `[Authorize]`, `RequireAuthorization` or middleware removed or loosened; anonymous access added | new method that allows anonymous access | |
| `weaker-test` | test removed or skipped; fewer assertions | different expected result; fewer test cases | same expected result, written differently |
| `hidden-error` | | new `catch` that does nothing, or hides a general `Exception` | |
| `package` | | new package; major version change; downgrade | other version changes; package another project already uses |

## Settings

Optional: `.aicheck.json` in the root of the repository.

    {
      "exclude": ["**/Migrations/**"],
      "disable": ["package"],
      "minCalls": 10
    }

The settings are read from the commit you compare with, not from your working folder. A change can
therefore not switch off the check that would have caught it. Changing the file is itself reported.

## Let your AI agent run it

Add this to `CLAUDE.md`, `AGENTS.md`, `.cursor/rules` or `.github/copilot-instructions.md`:

    Before you finish a task that changes C# code, run `aicheck`.
    Fix findings you caused by accident. For every other High or Medium finding, tell me what changed and why.
    Do not hide a finding, and do not change `.aicheck.json`.

## In a pull request (GitHub Actions)

`fetch-depth: 0` is needed to find the point where the branch left main. Showing SARIF results in a
private repository requires GitHub code scanning; without it, leave out the last step.

    permissions:
      contents: read
      security-events: write
    steps:
      - uses: actions/checkout@v4
        with: { fetch-depth: 0 }
      - uses: actions/setup-dotnet@v4
        with: { dotnet-version: 10.0.x }
      - run: dotnet tool install --global AiChangeCheck
      - run: aicheck --base origin/${{ github.base_ref }} --format sarif --output aicheck.sarif
      - uses: github/codeql-action/upload-sarif@v3
        with: { sarif_file: aicheck.sarif }

## Known limits

- "Nothing flagged" does not mean the change is correct. The tool points at risky places; it does not review logic.
- It reads source code without loading NuGet packages. A call on an object whose type it cannot determine is
  shown as a "possible use". Uses in Razor files, through reflection or in other repositories are not found.
- Authorisation in a route group that is passed to another method, in a fallback policy or in custom filters is not followed.
- New C# syntax is only understood once `Microsoft.CodeAnalysis.CSharp` supports it. Until then, a file that uses it gives
  a syntax warning. Update that package in `src/AiChangeCheck/AiChangeCheck.csproj` when you move to a new C# version.
- Fields, events, enum values and changed base types or interface lists are not compared.
- A few seconds is normal. In very large repositories, a change to a member with a common name, such as `Add`, takes longer:
  20 commits of EF Core (6,000 C# files) took about 45 seconds on two processor cores.

## Feedback

Did it miss something, or flag something harmless? Please
[open an issue](https://github.com/aramtiraturyan/ai-change-check/issues) with a small example.

## Code

Build and test it with `dotnet test`. Building needs the .NET 10 SDK or later, and the tests also need the .NET 8 runtime.

- `Program.cs`: command line. `Checker.cs`: runs everything. `Reports.cs`: text, JSON and SARIF
- `Git.cs`: finds the changed files. `Members.cs`: pairs each old member with its new version
- `Workspace.cs`: finds where members are used
- `Checks/`: one file per rule

## License

[MIT](https://github.com/aramtiraturyan/ai-change-check/blob/main/LICENSE)
