# ForgePilot — Project Details

Architecture, invariants and the reasoning behind the non-obvious decisions.
[README.md](README.md) covers installation and usage; this is the document to
read before changing anything.

---

## 1. What this is

A Visual Studio 2026 extension that drives the **Claude Code CLI** from a tool
window. The CLI does the agentic work — planning, reading, editing, running
commands. ForgePilot is a host: it launches the CLI, speaks its streaming
protocol, brokers tool permissions, renders the transcript, and persists
sessions.

Forked from [VsAgentic](https://github.com/adospace/vs-agentic) (MIT). The CLI
transport, session store and permission pipe are upstream's design; the UI, the
session controls and the completion path are this fork's.

---

## 2. Solution layout

| Project | Target | Role |
|---|---|---|
| `ForgePilot.VSExtension` | net472 | VSIX entry point: package, tool windows, options, MEF completion provider |
| `ForgePilot.UI` | net472 | Shared WPF — view models, theme dictionaries, WebView2 transcript, banner views |
| `ForgePilot.Services` | net472 | CLI process host, chat service, session store, completions |
| `ForgePilot.Services.McpPermissionServer` | net472 | Stdio MCP server the CLI spawns to ask permission |
| `ForgePilot.Desktop` | net472 | Standalone WPF host — the fast loop for UI work |
| `ForgePilot.Console` | net472 | Console host; also the completion latency and git harnesses |
| `ForgePilot.Tests` | net472 | xunit suite over the checkable logic — not shipped in the VSIX |

`ForgePilot.Desktop` and the extension share **everything visual**. UI changes
should be checked there first — it starts in seconds, where a VS experimental
instance does not.

`net472` throughout, because that is what the VSSDK requires. This has teeth:
**`System.Index` and `System.Range` do not exist** in the framework. PolySharp
supplies them as source polyfills in the five projects that reference it, so
`x[^1]` and `x[1..]` compile there — but **`ForgePilot.Tests` has no PolySharp
reference**, and the error it produces (`CS0518: Predefined type 'System.Index'
is not defined`) does not name the missing package. Use `Count - 1` and
`Skip`/`Take` in the test project.

---

## 3. How a turn works

```
ChatSessionViewModel.SendAsync
  └─ IChatService.SendMessageAsync
       ├─ ClaudeCliProcessHost.EnsureStartedAsync   (launch or reuse the CLI)
       ├─ EnsureDispatcherStarted                   (one reader per event channel)
       ├─ write one user message line to stdin
       └─ consume events until `result`
            ├─ system/init      → session id, model in effect, tool list
            ├─ assistant/text   → transcript prose
            ├─ assistant/tool_use → tool card; permission via the MCP pipe
            └─ result           → usage, cost, end of turn
```

The CLI runs in **print mode** with bidirectional stream-json:

```
claude -p --input-format stream-json --output-format stream-json --verbose
       --permission-mode <mode> [--model <id>]
       --permission-prompt-tool mcp__ForgePilot__approval_prompt
       --strict-mcp-config --mcp-config <temp.json>
       [--resume <session-id>]
       [--exclude-dynamic-system-prompt-sections]
       --append-system-prompt "<AskUserQuestion nudge>"
```

`--exclude-dynamic-system-prompt-sections` (on by default,
`ForgePilotOptions.ExcludeDynamicSystemPromptSections`) moves the per-machine
sections — cwd, env info, memory paths and git status — out of the system prompt
and into the first user message, so the cached prefix stops changing. Prompt
caching itself is the CLI's own doing and was already happening; what this
changes is how much of it survives. Git status is the section that matters,
because it changes the moment any file is edited, and while it sits inside the
system prompt a new session can never reuse an earlier one's cached prefix.

Measured across two sessions with a git change between them:

| | cache_read | cache_write | latency |
|---|---|---|---|
| without the flag | 25,350 | 7,239 | 7.8s |
| with the flag | 29,134 | 3,267 | 5.9s |

It is **ignored alongside `--system-prompt`** and only applies with the default
prompt. This host uses `--append-system-prompt`, which keeps the default and adds
to it, so the flag applies here — but the completion provider replaces the system
prompt outright and therefore cannot benefit from it at all (§7).

### Invariants

- **One turn at a time.** Serialised by the view model's `IsBusy` gate, so a
  single `_activeTurn` reference is sufficient.
- **The dispatcher binds to a channel, not to liveness.** See §4.
- **Settings changes stop the process; they do not restart it.** The next
  `SendMessageAsync` relaunches with the new arguments, and because
  `_cliSessionId` survives, that relaunch passes `--resume` and keeps the whole
  conversation. Restarting eagerly would spawn a process that then sits idle.

---

## 4. Traps that have already bitten

Each of these was a real defect. They are recorded because the code looks
correct without the explanation.

### The dispatcher must track the channel, not just "is it running"

Every CLI restart builds a **new** event channel. The old dispatcher loop is
still awaiting the old one — its writer is only completed from the process
`Exited` callback, which fires asynchronously *after* `Stop()` returns. A
liveness-only check (`_dispatcherTask is { IsCompleted: false }`) therefore sees
the stale loop as healthy, declines to start one for the new process, and
nothing ever reads the new channel. **Symptom: change the model, then send a
message, and it hangs forever.** `EnsureDispatcherStarted` compares
`ReferenceEquals(_dispatcherReader, _host.EventReader)`.

### Cache reads are a size, not a total

`cache_read_input_tokens` is the whole conversation prefix, re-read on **every**
turn. Summing it counts the same tokens once per exchange — a six-message chat
reported 168k. Input, output and cache writes accumulate; cache reads do not.
The composer shows *context size* (`input + cacheRead + cacheWrite + output` for
the last turn), which is what `/context` reports independently.

### The result event's cost field is `total_cost_usd`

Not `cost_usd`, which does not exist — the old lookup silently never matched and
cost stayed at zero all session. It is also **already cumulative**, so it must be
assigned, never accumulated.

### Never render the result event's `result` field

It holds the turn's closing text, which after a successful `/compact` is the
**previous** turn's reply. Rendering it resurrects the last answer under the new
command. Built-in slash commands emit ordinary `assistant` text blocks, so the
normal path already covers them; there is nothing this field adds.

### A model that names itself is not evidence

Models routinely misidentify themselves. The only reliable source is the
`model` field on the CLI's `system/init` event, surfaced as
`IChatService.ActiveModel` + the `ModelReported` event. When no model is pinned,
`--model` is omitted entirely and the CLI uses the **account default**, which
cannot be inferred from settings — so the chip shows `Default` until init says
otherwise, rather than guessing.

### Chip changes must be written back to the options page

New sessions are built from `ForgePilotOptionsPage`. A chip that only mutates the
in-memory options object works for the running session and silently reverts the
moment another session opens. `ForgePilotPackage.PersistSessionSettings` closes
this.

### A restored tool window has no view model

Making the window non-`Transient` (so the dock position persists) is exactly what
makes VS restore it on startup — and restoration constructs the pane directly,
bypassing `OpenOrActivateSessionAsync`. **Symptom: black transcript, dead chips,
disabled send button.** `OnToolWindowCreated` calls
`ForgePilotPackage.EnsureSessionLoaded()`.

### …but that hydration must not run on the creation stack

VS holds each pane in a `Lazy<T>`. Calling `ShowToolWindowAsync` from inside
`OnToolWindowCreated` re-enters that lazy initializer:
*"The value factory has called for the value on the same instance."*
`EnsureSessionLoaded` first awaits
`Dispatcher.Yield(DispatcherPriority.Background)`.

### The control outlives the session

`ChatSessionControl.Initialize` is called once per session, on the **same**
control and the **same** WebView. It must detach the previous view model (named
handlers — a lambda cannot be unsubscribed) and clear the transcript, or a new
session renders on top of the old conversation. The static
`VSColorTheme.ThemeChanged` subscription must be made once per control, not once
per session.

### Deleting a session: the package decides, not the list

`SessionListViewModel.SelectedSession` tracks list selection;
`ForgePilotPackage._activeSessionId` tracks what is on screen. They diverge.
Deciding "was this the open session?" from the former closed the whole panel.
The view model computes a replacement and raises
`SessionRemoved(removed, replacement)`; the package compares against
`_activeSessionId` and swaps the window in place.

### Enter with the completion popup open

Enter commits the **highlighted** row, and committing a command now runs it. The
list filters asynchronously, so the highlight can lag what has been typed —
typing `/compact` could execute `/usage`. `CommitMentionSelection` accepts the
highlight only when it actually completes the typed text; otherwise Enter sends
the text verbatim. Tab stays completion-only.

### `pre code` inherits inline code's `white-space`

Inline code sets `white-space: nowrap` so a short identifier never breaks
mid-token. A fenced block inherited it and collapsed onto one horizontally
scrolling line — which is most of what a coding assistant says. `pre code` must
set `white-space: pre` explicitly.

### A diff span made `display: block` doubles its line spacing

`.hljs-addition` / `.hljs-deletion` need `display: block` to get a full-width
colour band. That turns the newline *between* two spans into its own line box
and the whole diff renders double-spaced. `collapseDiffLineBreaks` strips the
single-newline text node that follows each coloured span.

Related: `.hljs-addition` was grouped with the string-literal colour rule, so
added lines were highlighted as strings and `+`/`−` lines carried no diff colour
at all. The diff colours are their own four CSS variables per theme.

### An untagged fence still has to be detected as a diff

Claude Code frequently emits a diff in a bare ``` fence. `looksLikeUnifiedDiff`
is deliberately strict — a header (`diff --git`, `@@ … @@`, or `---` plus `+++`),
or failing that at least two changed lines making up half the content with no
prose — because a markdown list of `- item` lines is otherwise indistinguishable
and would render as deletions.

### `Loaded` never fires without a `PresentationSource`

`FrameworkElement.Loaded` is raised when the element is connected to a
presentation source, not when it is constructed. Anything rendered offscreen
through `RenderTargetBitmap` (`ForgePilot.Desktop --render`) never gets it, so
initialisation hung off `Loaded` silently does not run. Kick such work off from
the constructor or an explicit call instead.

### `CachingCompletionService` has a capacity floor

The constructor does `Math.Max(16, capacity)`. A test — or a caller — that
passes `capacity: 2` gets 16, and an eviction test written against the requested
number passes or fails for the wrong reason.

### `ExplicitInvocation` needs a command to reach it

The proposal source handles only `ProposalScenario.ExplicitInvocation`, which
Visual Studio raises for `Edit.NextSuggestion`. Nothing invokes that by default,
so the feature was unreachable despite working. `RequestCompletionCommand`
exists to invoke it and ships a default `Alt+\` binding.

### The `[10.0.0]` strict pins are load-bearing

`Microsoft.Bcl.AsyncInterfaces` and friends are pinned to exactly `[10.0.0]`
because every VS 2026 patch ships a `10.0.0.x` of them and compiling against the
floor is what keeps strong-name binding working across the lineup. A package
bump that raises a *transitive* floor past the pin (CommunityToolkit.Mvvm 8.4.2
requires `>= 10.0.1`) produces `NU1608` plus `MSB3277`, and the VSIX still
builds — with two assembly versions in it. `dotnet nuget why <project> <package>`
names the culprit; guessing does not.

### `TextBox` styling and `DynamicResource`

Assigning `Foreground` in code outranks the XAML `DynamicResource` and freezes
the control on one palette across a theme switch. Use `SetResourceReference` to
set, `ClearValue` to restore.

### PowerShell 5.1

`sc` is an alias for `Set-Content` — use `sc.exe`. Redirecting a native
executable's stderr with `2>&1` wraps each line in an `ErrorRecord` and can turn
a successful run into a failure under `$ErrorActionPreference = 'Stop'`.

### Do not write escape-bearing code through a shell heredoc

`chat-template.html` was blanked twice by editing it through a bash heredoc. A
backslash escape in the content — a JavaScript newline regex, a Windows path in
a markdown table — arrives in the file as the character it denotes rather than
as the two characters written. The page then dies with
`Invalid regular expression: missing /` and the transcript renders blank, with
no other symptom. Writing *this very paragraph* through a heredoc mangled it
twice before it was written with an editor instead.

Edit such files with an editor. Where the JavaScript genuinely needs a newline,
`String.fromCharCode(10)` carries no backslash at all and cannot be mangled.

The same class of damage reaches C# and the shell. A `\n` written into a
heredoc arrives as a real newline and produces `CS1010: Newline in constant`. A
**`0x00` byte cannot survive a heredoc at all** — it is stripped silently, so a
search pattern containing one matches nothing and the edit appears to succeed
while changing nothing. Build both with `chr(92)` and `chr(0)` in code instead of
writing the character.

`CompletionContext.cs` carried a raw `0x00` byte inside a string literal from its
original commit, which made the file register as **binary** to `grep` and `git
diff`. Same character at runtime, invisible cost in every search that silently
skipped it. It is now the `\0` escape.

**Reading a file in text mode and writing it back changes its line endings.**
Python's universal newlines turn CRLF into LF on read; writing that string back
converts the whole file, and a four-line change arrives as a 400-line diff. Three
files were churned this way in one sitting. Check against `HEAD` before
committing, and restore the file's own style rather than the tool's default.

**Git Bash rewrites arguments that look like paths.** `/quiet` became
`C:/Program Files/Git/quiet` and killed a VSIX install with exit 209;
`/TestAdapterPath:` became a bogus path and made vstest report a missing test
source. Anything starting with `/` that is a *switch* and not a path must be run
from PowerShell.

---

## 5. Permissions

The CLI is launched with `--permission-prompt-tool mcp__ForgePilot__approval_prompt`
and a generated MCP config pointing at `ForgePilot.Services.McpPermissionServer`,
extracted to `%LocalAppData%\ForgePilot\helpers\<hash>\`. The CLI spawns it as a
stdio MCP server; it connects back over a named pipe with a handshake secret and
relays each request to `IPermissionBroker`, which raises the in-chat banner.

**MCP servers the user has configured for Claude Code now load.** They used to
not: `--strict-mcp-config` was passed unconditionally, which restricted the
session to the generated config and therefore to ForgePilot's own permission
server. A connector someone has set up for Claude Code is part of how they work,
and silently dropping it made the panel a worse Claude Code than the terminal.

The flag is now conditional on `ForgePilotOptions.EnableUserMcpServers`
(default **on**, exposed on the options page). The switch stays because an MCP
server is third-party code the CLI spawns at startup, and one that hangs stalls
the session before the first token.

The permission server is still passed in the generated `--mcp-config` either
way, so `--permission-prompt-tool mcp__ForgePilot__approval_prompt` resolves
regardless. The init event reports what loaded — `Session environment: N tools,
M commands, K MCP servers (name=status, …)` in the log — which is the quickest
way to see whether a user server came up.

`CliPermissionMode` maps to `--permission-mode`:

| Enum | Flag | Behaviour |
|---|---|---|
| `Default` | `manual` | Prompt for every gated tool call |
| `AcceptEdits` | `acceptEdits` | File edits auto-accept; everything else prompts |
| `Plan` | `plan` | Propose an approach; touch nothing |
| `Auto` | `auto` | CLI decides per call |
| `BypassPermissions` | `bypassPermissions` | Never prompt |

`default` is still accepted as a legacy alias for `manual`, but `manual` is what
is sent — naming the mode meant survives the alias being dropped.

---

## 6. Rendering

The transcript is **not WPF**. It is a WebView2 rendering
`ForgePilot.UI/Assets/chat-template.html` (inline CSS, `showdown.min.js` and
`highlight.min.js`), driven from C# through `ExecuteScriptAsync`. That single
file carries most of the look.

Everything is **inlined on purpose**: the page is handed to the WebView with
`NavigateToString`, which gives it an opaque origin, so a relative path or a CDN
URL cannot load. `assets/vendor-highlight.ps1` rebuilds `highlight.min.js` —
cdnjs's "common" bundle omits C#, PowerShell, TypeScript, JSON, YAML, Markdown
and diff, which between them are most of what a Visual Studio transcript
contains, so the script concatenates the bundle with those language files.

Structured renderers run before markdown and return `null` to fall through:

| Function | Trigger |
|---|---|
| `tryRenderTodos` | every line is a `- [ ]` / `- [x]` / `- [~]` item |
| `tryRenderDiff` | unified-diff markers |
| `tryRenderUsage` | **two or more** `<label>: N% used` lines |

`tryRenderUsage` matches the `N% used` shape rather than the surrounding
sentence, which is wording Anthropic can change. Requiring two or more lines is
what stops an ordinary answer mentioning a percentage from being hijacked.

Theming: `ClaudeThemeManager` swaps `ClaudeTheme.Dark.xaml` / `.Light.xaml`
(brush keys prefixed `Fp*`) on `VSColorTheme.ThemeChanged`, and pushes the same
palette into the WebView as CSS custom properties. The panel keeps Claude's
colours rather than adopting Visual Studio's; only the light/dark *variant*
follows the IDE.

---

## 7. Completions

`ICompletionProvider` → `ClaudeCliCompletionProvider` → `CachingCompletionService`
→ `ForgePilotProposalSource` (MEF, `ProposalSourceProviderBase`).

Authenticated by the CLI's subscription login. There is deliberately **no API key
path** — it was removed.

Measured on this machine:

| Path | Latency |
|---|---|
| `claude --version` (node boot alone) | ~1.0s |
| One-shot `claude -p`, trivial prompt | 7.6–9.8s |
| One-shot `claude -p`, real FIM prompt | 9.5–11.1s |
| First turn on a fresh long-lived process | 14.2s |
| Second turn on that same process | 3.3s |
| Trivial priming turn | 3.9s / 7.9s / 10.7s on three separate runs |
| Steady state, long-lived process | **1.9s – 30s+** |

That last row is the honest one, and the spread is the finding. **Latency here is
not governed by anything this extension controls.** Three separate probes ruled
out the plausible levers:

- *Not prompt size.* Larger context measured **faster**: 314–543 char prompts
  averaged 15.0s, 2.8–3.5 KB prompts averaged 2.4s.
- *Not turn count.* Latency does decay over a session (29.5s, 11.1s, 4.3s, then
  2–5s), but priming four times and then sending real work gave 14.3s, 11.9s,
  5.3s — straight back up.
- *Not warm-up depth.* One priming turn and four priming turns produce
  indistinguishable first-real-request times. Four cost three extra turns of
  subscription usage to learn nothing, so the provider primes **once**.

The same trivial priming turn taking 3.9s, 7.9s and 10.7s on three runs is the
clearest statement of the situation: the variance is service-side. Treat any
single measurement as noise.

So the provider keeps one process alive (`--model haiku --tools "" --safe-mode`,
recycled every 20 turns) because a warm second turn is reliably cheaper than a
cold first one, primes once on enable to move that first turn off the user's
clock, and handles **only** `ProposalScenario.ExplicitInvocation`. `TypeChar` is
not handled, and could not be: a suggestion that lands 15s after you typed past
it is worse than none. This is a press-a-key-and-wait feature, and the UI says
so rather than pretending otherwise.

### How "no suggestion" was really four defects

The user-visible symptom was that completions came back empty. The model was
answering throughout — for a caret the extension reported as `<no suggestion>`,
the raw CLI returned `'0'`.

1. **The timeout could not cover a cold start.** `RequestTimeout` was a flat 20s
   and session set-up alone is 11–14s. Now `CompletionOptions.TimeoutSeconds`,
   default 30, clamped 5–180.
2. **A timeout killed the process.** `CompleteAsync` caught
   `OperationCanceledException` and called `StopProcess()`, destroying the one
   thing that makes the design work: the next request paid a fresh cold start
   and, by defect 1, timed out too. One slow completion condemned every
   completion after it. This is why a "warm" run never measured faster than a
   cold one — there was never a warm run.
3. **A timeout was cached as "nothing to suggest here."**
   `CachingCompletionService` stored whatever came back, guarded only by the
   caller's cancellation token — which cannot see the provider's own request
   timeout, a linked source the provider catches internally before returning an
   ordinary `null`. A timed-out caret then returned empty *instantly from
   cache* for the rest of the session.
4. **The path had no logger at all.** `CompletionServiceHost` constructed the
   provider with its logger argument omitted, so it received `NullLogger` and
   every `[Completions]` diagnostic went nowhere. Searching the logs for a
   feature that was timing out on every request produced zero lines.

`CompletionResult` / `CompletionStatus` now carry Suggested, Declined, TimedOut,
Failed, Busy and Cancelled, and only the two statuses that describe the caret
are `IsCacheable`. A timeout keeps the process: the orphaned turn's result is
counted in `_resultsToDiscard` and drained before the next turn's answer is
believed — without that, a completion computed for the previous caret would be
inserted at the current one, which is worse than being slow. The counter is
incremented only inside `RequestAsync`, the one place that knows the turn
actually reached stdin; incrementing it on any cancellation invents an orphan
and makes the next request wait out the drain budget for a result that is never
coming.

**stdin must be wrapped explicitly.** net472's `ProcessStartInfo` has no
`StandardInputEncoding`, so the writer .NET returns encodes with the system ANSI
code page and any non-ASCII in the file being completed — Cyrillic, CJK, an
em-dash in a comment — reached the CLI as `?`. The chat host had guarded against
this since the beginning (§4) and the completion path had not. Its
`StreamWriter.NewLine` also defaulted to CRLF where the chat host forces `
`.

Visual Studio raises `ExplicitInvocation` for `Edit.NextSuggestion`, which has
no default binding — so the whole path was unreachable in a stock install.
`RequestCompletionCommand` — **Request Claude Completion** on the
**Extensions** menu — is ForgePilot's own route in, and it does not go through
VS's inline-completion machinery at all. It carries a default **`Alt+\`**
shortcut: VS Code binds `editor.action.inlineSuggest.trigger` to it and Copilot
for Visual Studio uses the same chord, while VS itself ships no `Alt+\`
binding, so it collides with nothing. `Ctrl+Alt+<key>` was avoided
deliberately — `Ctrl+Alt` is AltGr on non-US layouts, where it is how a
backslash is typed in the first place. `EnabledWhen` is
`EditorContentType("text")`, so the binding is inert where it could do nothing.

It **inserts** rather than drawing ghost text. Ghost text is the editor's to
draw, and driving it from outside means owning a `SuggestionProviderBase`
session — a lot of code that cannot be exercised outside a VS instance. A
completion the user asked for and waited seconds for is one they already
decided they want, and a single buffer edit is one `Ctrl+Z` to undo.

`--bare` looks like the right flag and is not — it reads auth strictly from
`ANTHROPIC_API_KEY` and never the OAuth login. `--safe-mode` drops CLAUDE.md,
MCP, hooks and plugins while explicitly leaving auth intact.

Measure with:

```
ForgePilot.Console --complete <file> <line> <col> [runs]
```

It calls the provider **directly**, not the cache — a cache hit reports ~0ms and
tells you nothing.

---

## 8. Testing without Visual Studio

Most of the stack can be exercised without an experimental instance, and should
be.

| Question | How |
|---|---|
| Does the CLI behave as assumed? | Drive `claude` directly with the same flags |
| Does the service layer work? | `ForgePilot.Console` — real `ClaudeCliChatService` |
| Does the UI render? | `ForgePilot.Desktop` |
| What is completion latency? | `ForgePilot.Console --complete` (add `--no-warm` for the cold cost) |
| What does the repo bar read? | `ForgePilot.Console --git [path]` |
| What does the chrome look like? | `ForgePilot.Desktop --render <out.png> [light\|dark] [w] [h]` |
| Does the checkable logic still hold? | `assets/run-tests.ps1` |

`--git` prints every field `GitRepositoryService` resolved plus the elapsed
time — the eight git invocations take ~440ms on this machine, which is why the
bar refreshes on events rather than a timer.

`--render` renders `window.Content` into a `RenderTargetBitmap` offscreen. It
renders the *content*, not the `Window`, because an unshown window has no
client area to render. It pumps the dispatcher at `DispatcherPriority.Loaded`
and waits for the repo bar to resolve before capturing. The transcript area
comes out blank: WebView2 is a hosted native control and does not participate
in WPF's visual tree. **Do not screen-capture the desktop to see the app** —
`--render` captures only the app's own visual tree, which is both sufficient
and the only thing it can see.

`run-tests.ps1` exists for one detail: the suite targets net472, so it runs
under `vstest.console` rather than `dotnet test`, and vstest does not find the
xunit adapter for a .NET Framework assembly on its own — the adapter ships in
the package's `build/net462` folder and is never copied to the output. Without
`/TestAdapterPath:` the run reports **"No test is available"**, which reads like
an empty suite rather than a missing adapter.

The suite covers what can be checked without a UI: the stream-protocol
readers, the completion context and cache, the permission broker's decisions,
the git parsers, and transcript search. It deliberately does not test WPF.

**`ForgePilot.Console` uses `ConsoleOutputListener` and never touches
`ChatSessionViewModel`.** It validates the service layer only. A feature working
there does not mean it works in the extension — that mistake has been made
already.

Logs, which are usually faster than reasoning about the code:

```
%AppData%\ForgePilot\logs\ForgePilot-<date>_NNN.log   service + view model
%AppData%\ForgePilot\logs\window-<date>.log           window/session lifecycle
%AppData%\ForgePilot\logs\completions-<date>.log      every completion request
```

`window-*.log` and `completions-*.log` are plain file appends rather than Serilog
on purpose: `Log.Logger` is only configured inside `CreateChatViewModel`, so
nothing on the window-open path before that point would otherwise be recorded —
and that is exactly the stretch that fails silently. Completions have the same
problem for a different reason: they do not need the chat window to have ever
been opened, so routing them through a sink that only exists once it has been
would lose everything from a session where the user only ever pressed `Alt+\`.

`completions-*.log` records a line per request with its status and elapsed time.
It exists because the completion stack was previously constructed with its
logger argument omitted, so it received `NullLogger` and the entire path —
including requests that were timing out — produced no diagnostics whatsoever.

---

## 9. Storage

| Path | Contents |
|---|---|
| `%AppData%\ForgePilot\workspaces\` | Session index and transcripts, per workspace |
| `%AppData%\ForgePilot\logs\` | Serilog + window logs |
| `%AppData%\ForgePilot\.shown` | First-run marker for the auto-show |
| `%LocalAppData%\ForgePilot\helpers\` | Extracted MCP permission helper |
| `%LocalAppData%\ForgePilot\WebView2\` | WebView2 user data |

Separate from upstream's `%AppData%\VsAgentic\`, so both extensions can be
installed at once without sharing state.

---

## 10. Identity

Regenerated so this fork installs alongside upstream rather than replacing it —
a reused GUID means VS treats them as the same extension and **neither loads**:

| | |
|---|---|
| VSIX Identity | `ForgePilot.VSExtension.8f4b1c27-6d3a-4e59-9a10-b7c2e5d84f13` |
| Package | `d7a41f38-2c96-4e5b-8b31-9f60c2ae4d17` |
| Chat tool window | `5e9a2f14-7c63-4bd8-a1e7-0c9d4f6b83a2` |
| Options page | `b4e829c1-53fa-4d7e-9c02-6a8bd15f3e40` |

The chat window's GUID was itself regenerated once: VS persists dock placement
against the GUID, and the inherited one already had "MDI document tab" saved
against it, which beat the placement hints in `ProvideToolWindow`.

The update checker is disabled (early return, code retained). Upstream's
`MarketplaceItemName` would otherwise offer to "update" this fork into the
original extension.

---

## 11. Slash commands

`TryHandleLocalCommand` intercepts exactly one command — `/clear` — because it is
the only one that must touch the window as well as the conversation. Everything
else is forwarded to the CLI, which answers its built-ins in print mode.

The `/` picker is built from three sources, merged with duplicates dropped:
the workspace's own `.claude/commands` and skills (disk discovery), the three
commands hard-coded in `LocalCommands`, and **every command the CLI reported in
its init event** — built-ins, user, project and plugin commands, 44 of them on
this machine. The CLI's list is the authority on what will actually run, but it
is not known until the first turn, which is why the other two sources remain:
the picker is useful on a fresh session and complete after one message. The
cache is dropped when a turn ends and when the session changes.

`/cost` is **not** intercepted, and neither is `/usage`. The session flyout
shows the same figures, but the CLI's own answers are better — `/usage` reports
real subscription limits, which are not derivable from the event stream at all.
Intercepting them only shadowed the real answers with worse local guesses.

`/compact` is narrated (`NarratedCommands`): it can run for a while and prints
nothing on success, so the status line reads "Compacting…" and a confirmation is
emitted afterwards — but only if the turn rendered nothing itself, so a real
reply is never duplicated.

---

## 12. Repo bar and session flyout

Two surfaces sit either side of the composer.

### Repo bar

`RepoBarControl` below the composer: branch name, diff stat, and a button that
opens a pull request. `GitRepositoryService` is **read-only by design** — it
never commits, pushes or checks out, and the button opens a browser rather than
creating anything.

`gh` was considered and not used. `gh pr create --web` ends in a browser
anyway, so `gh` would contribute only base-branch detection, which
`git symbolic-ref refs/remotes/origin/HEAD` already gives locally; depending on
a separate tool the user may not have, to reach the same page, buys nothing.
Where `origin/HEAD` is absent — `git init`-ed repositories never have it —
`refs/remotes/origin/main` and `.../master` are probed directly.

The button refuses rather than guessing: on the default branch, on a detached
HEAD, without an `origin`, or on a host whose compare URL is unknown, it
disables itself and the tooltip says which. A guessed URL that 404s is worse
than a disabled button that explains itself. GitHub, GitLab and Azure DevOps
URL shapes are known; on a GitLab remote the button reads **merge request**,
because a button saying "pull request" that opens a page headed "New merge
request" is a small lie told to every GitLab user every time.

Refresh is event-driven: a `FileSystemWatcher` on `.git/HEAD` and `.git/index`
with a 750ms debounce, plus a refresh when a turn ends (the moment the stat is
most likely stale). Not a timer — the eight git invocations cost ~440ms.

### Session flyout

The ⓘ button next to the composer opens `SessionInfoControl`: **MCP SERVERS**,
**PLUGINS**, **SLASH COMMANDS**, **THIS SESSION** and **USAGE HISTORY**.

Connectors are merged from two sources: what is configured on disk and what the
CLI's init event says actually loaded. A server configured but not loaded says
so, because the failure mode worth surfacing is a connector that silently did
not come up.

The cost figure is labelled as an **equivalent API price, not a charge** — on a
subscription no money moves, and a running dollar amount beside a composer is
read as money leaving an account unless it says otherwise.

Usage per turn is accumulated from the `usage` object on assistant events, and
the total from `total_cost_usd` on the result event — assigned, not accumulated
(see §4). It is persisted onto the `SessionEntry` in the same index write as
the transcript, so the history survives a restart.

---

## 13. Open items

- Published as `er-abhishek.forge-pilot-1`. The build only produces the
  `.vsix`; publishing is a manual step with the owner's credentials.

  **Publish through the Marketplace web UI, not `VsixPublisher.exe`.** The CLI
  needs an Azure DevOps personal access token, and that route is going away:
  Microsoft's PAT documentation says global PATs stop working on 2026-12-01 in
  one section and 2027-01-27 in another, contradicting itself on the same page.
  The web flow needs no token at all — sign in at
  <https://marketplace.visualstudio.com/vs> with the Microsoft account, pick
  **Publish extensions**, then the publisher, then the extension's three-dots
  menu → **Edit** → the pencil icon beside the existing VSIX → the new file →
  **Save & Upload**.

  Uploading does **not** publish. The extension stays unlisted until you
  right-click it on the manage page and choose **Make Public**, and nothing
  warns you that you skipped it — the symptom is a version nobody can see.

  `publishManifest.json` is only read by the `VsixPublisher.exe` route; the web
  UI autopopulates from `source.extension.vsixmanifest`. It is kept correct
  anyway, and note the two files disagree on purpose: the vsixmanifest's
  `Publisher` is the display name ("Abhishek Singh") while the publish
  manifest's `publisher` must be the publisher **ID** (`er-abhishek`).

  Confirm a publish landed with the public gallery API rather than the web page,
  which renders too late to read:

  ```
  POST https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery
  Accept: application/json;api-version=3.0-preview.1
  {"filters":[{"criteria":[{"filterType":7,"value":"er-abhishek.forge-pilot-1"}],
    "pageNumber":1,"pageSize":1}],"flags":914}
  ```

  A live listing reports `flags: validated, public`; anything else means it is
  uploaded but not visible.
- Usage figures, cost and the flyout's live data have been exercised only
  through the init event. A full turn needs a valid CLI login.
- `tryRenderUsage` renders a `/usage` answer; a `/cost` answer is plain
  markdown.
- **Completion latency is unresolved and may not be resolvable here.** The
  correctness defects are fixed and the path is now diagnosable, but a single
  completion still ranges from 1.9s to past 30s for identical work, and §7
  records the levers that were ruled out. Anyone picking this up should start by
  reading `completions-<date>.log` across a real editing session rather than
  re-running the harness, which only ever measures one caret.
- The flyout's live "THIS SESSION" figures still need a message sent from the
  tool window itself to be confirmed; they have been verified only against the
  init event and the console harness.
