# Agent Mastermind

A desk for your Claude Code agents. Mastermind shows which agent, in which project, needs you or has just finished,
and lets you act from one place: jump straight to that session, send it a prompt, allow or deny what it asks. It also
carries handoffs between your projects — one project's agent writes the work down as a file, and you dispatch it to an
agent in the other, which reads it as it was written, never a retelling. It runs as a small Windows app beside VS Code,
and a VS Code extension connects each window to it. It is
built for Anthropic's Claude Code extension: its switch, send and allow / deny act in that extension's panel, not in
VS Code's own Agents window.

## Install

From the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=eventigizer.mastermind) or
[Open VSX](https://open-vsx.org/extension/eventigizer/mastermind).

## Build from source

You need the .NET SDK 10 or newer, and Node.js 22 for the extension.

- **The app** — `dotnet build app/Mastermind.csproj`. `app/run.bat` builds and runs it from source;
  `pwsh -File app/publish.ps1` builds the self-contained app as one folder, `out/app/`, with `Mastermind.exe` in it.
- **The extension** — in `extension/`: `npm ci`, `npm run build`, then `node smoke.js`, which prints PASS.
- **The packages** — `pwsh -File extension/pack.ps1` builds the app into `out/pack/app` and writes one `.vsix` per
  Windows target (x64 and ARM64) into `out/`; `-Install` also installs the x64 one into this machine's VS Code.

## Layout

- `app/` — the Mastermind app (C#, WPF): the hook listener, the panel and tray, and the handoff relay.
- `extension/` — the VS Code extension: starts the app, carries its settings in VS Code's Settings, shows the
  status-bar badge, and connects each window to the app.
- `handoff_contract.md` — the contract every part of the handoff system keeps.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by
[SignPath Foundation](https://signpath.org).

- Committers and reviewers: [dogadara](https://github.com/dogadara)
- Approvers: [dogadara](https://github.com/dogadara)

Privacy policy: this program will not transfer any information to other networked systems unless specifically
requested by the user or the person installing or operating it.

## Sponsor

Mastermind is free and open source. If it saves you time, you can support its development through
[GitHub Sponsors](https://github.com/sponsors/dogadara).

## License

MIT — see [LICENSE](LICENSE).
