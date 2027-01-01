# MOSMOS

![MOSMOS logo](src/MOSMOS.Desktop/Assets/MOSMOSLogo.png)

A Windows desktop autonomous coding agent built with **C# / .NET 10** and **WPF**.

> **Download:** Get the standalone Windows x64 executable (`MOSMOS.exe`, no .NET runtime required) from the [v1.0.0 Release](https://github.com/3NKBOT/MOSMOS/releases/tag/v1.0.0).

## Highlights

- **Multi-provider streaming:** Native adapters for Ollama, OpenAI-compatible, Anthropic Messages, and Google Gemini, with automatic local engine discovery (Ollama, LM Studio, Strata), retries, and fallback models. Models that time out before producing output (including reasoning-only streams) are temporarily excluded from fallback, routing, and model discovery instead of blocking later requests.
- **Autonomous agent:** Explicit **Build** and **Plan** modes, 35+ local tools (workspace inspection, `apply_patch`, C# Roslyn code intelligence, web search/reading, background jobs, `ask_user`, and approval-gated Windows desktop computer use), plus HTTP and stdio MCP tools.
- **Safety & verification:** Workspace-contained file operations, layered deny-first permissions, disk-verified edits, automatic `.NET` build/test verification, change journal, and Git/local checkpoints with rollback.
- **Readable agent trace:** Tool activity folds into a one-line summary (for example **Edited app.cs · Ran 47 commands**) that expands to the individual file edits and commands, with running state and failure counts kept visible.
- **Themes:** Twenty built-in palettes, including a black-and-green **Hacker** theme whose chat background becomes animated falling binary rain (a still frame when reduced motion is enabled), plus light and monochrome options.
- **Built-in browser:** tabbed side panel (alongside the code preview) with a WebView2 browser for previewing local HTML pages (with relative assets) and browsing the web from an address bar, plus a **Browser** action on HTML files in the code preview.
- **Context & extensibility:** Project memory, `AGENTS.md`/`CLAUDE.md` instructions, `@` mentions, compaction v2, lifecycle hooks, `SKILL.md` packs, `.mosmos/agents/*.md` custom agents, and headless `--exec` CLI mode.

## Build, Test, and Run

**Requirements:** Windows 10/11 x64 and [.NET 10 SDK](https://dotnet.microsoft.com/) (standalone `MOSMOS.exe` requires no .NET install).

```powershell
# Build
dotnet build MOSMOS.sln -c Release

# Run tests
dotnet test MOSMOS.sln -c Release

# Launch desktop app
dotnet run --project src/MOSMOS.Desktop

# Publish standalone single-file executable
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-standalone.ps1
```

## Architecture

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for project boundaries, contracts, and subsystem details.
