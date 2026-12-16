# IDE++ headless

`IdePlusPlus.Headless.exe` is IDE++ without a window: a stdio MCP server another app's model drives. Rosey's Developer hat is
the first user. Her model reads a repository through it, and asks IDE++'s own agent loop to propose a fix. The loop runs in a
git worktree of its own, so nobody's checkout is touched. A person reviews the diff, and only then is it committed.

It references Copilot.Core, the Anthropic and OpenRouter clients and Infrastructure. Nothing from Shell, Editor, Diff or
Roslyn, so there are no symbol or diagnostics tools: the worker finds code by text search and checks it by building.

## Commands

```
IdePlusPlus.Headless.exe mcp [--config <path>]      stdio MCP server (what Rosey starts)
IdePlusPlus.Headless.exe doctor [--config <path>]   checks the setup and says what to fix
IdePlusPlus.Headless.exe set-key <provider>         stores an API key typed on stdin (DPAPI, this Windows user)
```

The default config is `%LOCALAPPDATA%\IdePlusPlus\headless\headless.json`. Build it with
`dotnet publish src/IdePlusPlus.Headless/IdePlusPlus.Headless.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o <folder>`,
so the PCs that run it need no .NET runtime. Rosey installs it from a share and writes the config herself; see
RRS.RoseyUI/docs/developer-hat/SETUP.md in the FamRestApi repository.

## Config

```json
{
  "Provider": "anthropic",
  "Model": "claude-sonnet-5-5",
  "Effort": "High",
  "MaxIterations": 60,
  "ProposalTimeoutMinutes": 40,
  "WorktreeRoot": "C:\\rw",
  "Workspaces": [
    {
      "Name": "FamRestApi",
      "Path": "C:\\RoseyWork\\FamRestApi",
      "Remote": "https://rrs0003.redrose.local:8079/tfs/VB.NET/_git/FamRestApi_git",
      "RemoteGitConfig": [ "http.https://rrs0003.redrose.local:8079.allowNTLMAuth=true" ],
      "BaseRef": "origin/master",
      "Checks": [ "dotnet build FamRestApi/FamRestApi.csproj -nologo -v:q" ],
      "AllowBuildFileEdits": false
    }
  ]
}
```

- `Provider` is `anthropic`, `deepseek`, `openrouter` or `openai`. `openai` means any OpenAI-compatible endpoint and needs
  `BaseUrl`, the address `/chat/completions` is added to (usually ending `/v1`). `Model` defaults to `claude-sonnet-5-5` for
  anthropic and `deepseek-v4-pro` for deepseek; the others must name one.
- The app that starts the server can choose for the user: `IDEPP_HEADLESS_PROVIDER`, `IDEPP_HEADLESS_MODEL` and
  `IDEPP_HEADLESS_BASE_URL` override the config, and the key is the first of `IDEPP_HEADLESS_API_KEY`, the provider's own
  variable (`ANTHROPIC_API_KEY`, `DEEPSEEK_API_KEY`, `OPENROUTER_API_KEY`) and IDE++'s secret store (`set-key`).
- `Remote`, when set, is cloned into `Path` in the background the first time the server starts and finds no folder there.
  The workspace's tools say "still being cloned" until it is done; a failed clone is tried again two minutes later.
  `RemoteGitConfig` entries are passed to the clone with `--config`, so they also stay in that clone for later fetches and
  pushes.
- If git has no `user.name`/`user.email` for the user, apply_fix commits as `IDEPP_HEADLESS_GIT_NAME`/`_EMAIL`, or the
  Windows account.
- `Path` is a clone kept for this. Proposals never edit it; each gets a worktree under `WorktreeRoot`.
- `BaseRef` is what a proposal starts from. An `origin/...` ref is fetched first.
- `Checks` are command lines a person wrote, run through `cmd /s /c` in the worktree after the worker hands in. The model
  can't add to them.
- `AllowBuildFileEdits` lets the worker edit .csproj, .props, .sln, nuget.config, package.json and the like. Off by default:
  an edit to one can make the next build run a command.
- `WorktreeRoot` defaults to `<DataRoot>\worktrees`. Keep it short; a deep repository built under a long path can pass
  Windows' 260-character limit.

## Tools

| Tool | Annotation | What it does |
|---|---|---|
| list_workspaces, read_file, list_files, search_text, find_files, git_log, git_show | read-only | Read a workspace's clone, or a proposal's worktree when `proposal` is given |
| list_proposals, get_proposal | read-only | `get_proposal` waits up to `waitSeconds` (600 max) for a running worker |
| propose_fix | changes state | New branch `rosey/<ticket or slug>-<id>` and worktree, runs the worker, then the checks; waits up to `waitSeconds` (default 240) |
| revise_fix | changes state | A fresh worker in the same worktree, given the goal, the change so far and the feedback |
| stop_proposal | changes state | Stops a running worker; the worktree stays |
| apply_fix | destructive | `git add -A` and commit, only if the diff still has the `diffHash` the person was shown; adds `Approved-by:` |
| push_fix | destructive | Pushes a `rosey/*` branch to origin, only after apply_fix |
| open_pull_request | destructive | `gh pr create` for a pushed branch (GitHub only; a TFS remote is refused with a pointer to the TFS tools) |
| discard_fix | destructive | Removes the worktree, and the local branch unless it was pushed |

One worker runs at a time. The worker's tools are read/search, `edit_file` (replace exactly-once text, or a whole file; keeps
CRLF and a BOM; refuses `.git`, junctions, Windows' alternative names for a file, build files unless allowed, and files that
aren't UTF-8), `git_status`, `git_diff`, `run_build` and `run_tests` (fixed `dotnet` arguments) and `submit_proposal`.
The goal and any feedback reach it fenced as data. The worktree's CLAUDE.md, AGENTS.md and .github/copilot-instructions.md
go into its system prompt.

The diff hash is the first 16 hex digits of the SHA-256 of `git diff --cached --binary <base>` after `git add -A`, line
endings normalised. It covers everything on the branch since the base, committed or not.

## State

`<DataRoot>` is `%LOCALAPPDATA%\IdePlusPlus\headless` unless the config says otherwise.

- `proposals\<id>\proposal.json`: status, the worker's summary, plan, risks and tests, the checks, the hash, tokens.
- `proposals\<id>\diff.patch`, `transcript.jsonl` (each model turn), `commit-message.txt`.
- A proposal still marked running when the host starts was cut off (Rosey closed, the PC restarted). It becomes
  `interrupted`; revise_fix carries on from its worktree.

## Tests

`tests/IdePlusPlus.Headless.Tests`: config, providers (key order, the OpenAI-compatible client), background clones, the write guard, edit_file, the store, the hash, the process runner, and
end-to-end runs against a temp git repo with a scripted model. One test starts the real exe over stdio and checks each tool's
annotations. `LiveSmokeTests` calls the real provider and runs only with `IDEPP_HEADLESS_LIVE=1`; the `IDEPP_HEADLESS_*`
variables above pick which one.
