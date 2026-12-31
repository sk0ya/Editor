# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

```bash
# Build entire solution
dotnet build Editor.sln

# Run all tests
dotnet test tests/Editor.Core.Tests/

# Run a single test by name
dotnet test tests/Editor.Core.Tests/ --filter "FullyQualifiedName~VimEngineTests.DD_DeletesLine"

# Build release
dotnet build Editor.sln -c Release
```

## Architecture

This is a WPF Vim editor split into three layers with a strict dependency rule: **Editor.Core has zero WPF dependencies**.

```
Editor.Controls.Defaults → Editor.Controls → Editor.Core
Editor.Core.Tests → Editor.Core
```

### Editor.Core (net9.0 — pure logic)

The Vim engine is driven by `VimEngine.ProcessKey(string key, bool ctrl, bool shift, bool alt) → IReadOnlyList<VimEvent>`. Callers feed raw key names and receive a list of events to act on (text changed, cursor moved, mode changed, save requested, etc.).

**Key data flow:**
1. `VimEngine.HandleNormal` feeds keys to `CommandParser.Feed(key)` which accumulates `[count][operator][motion]` sequences and returns `(CommandState, ParsedCommand?)`.
2. When `CommandState.Complete`, `ExecuteNormalCommand(ParsedCommand)` dispatches to motion/operator handlers.
3. Double-operator commands (`dd`, `yy`, `cc`) are identified by `ParsedCommand.LinewiseForced == true && Operator != null` and handled **before** the main switch in `ExecuteNormalCommand`.
4. `MotionEngine.Calculate(string motion, CursorPosition, int count)` handles all motion arithmetic against `TextBuffer`. It is stateless and takes the buffer as a constructor argument.
5. `ExCommandProcessor.Execute(string cmdLine, CursorPosition)` handles all `:` commands and returns `ExResult` which may contain a `VimEvent` (e.g. `QuitRequested`, `OpenFileRequested`).

**Critical parser rules:**
- `g` and `z` are **motion prefixes**, not operators — they are handled with explicit `if` checks before the operator `switch` in `CommandParser.TryParse`.
- `'v'` is **not** an operator — it goes through `ParseMotion` and becomes a complete single-key command.
- `FindNext` searches from `column + 1` (Vim `n` semantics — skips current position).

**Buffer system:** `BufferManager` manages multiple `VimBuffer` instances (each wraps a `TextBuffer` + `FilePath` + `UndoManager`). `UndoManager` stores snapshots (lines + cursor, max 1000 entries) and is driven by `VimEngine` — it calls `Snapshot()` before mutating operations and `Undo()`/`Redo()` on `u`/`Ctrl+R`.

**Registers:** `RegisterManager` (in `Editor.Core.Registers`) manages named registers `a–z`, unnamed `"`, clipboard `+`/`*`, and blackhole `_`. Uppercase register names (e.g. `"A`) append to the lowercase register. Clipboard is abstracted via `IClipboardProvider` so the core has no WPF dependency. The WPF implementation `WpfClipboardProvider` lives in `Editor.Controls`.

**Marks & Macros:** `MarkManager` stores marks by letter and a jump list (max 100, navigated via `Ctrl+O`/`Ctrl+I`). `MacroManager` records `VimKeyStroke` sequences into named registers and replays them.

**Config:** `VimConfig` loads `.vimrc`/`_vimrc` from home or the project directory on startup. It parses `set` options via `VimOptions` (30+ toggles and key=value settings like `tabstop=4`) and registers normal/insert/visual remaps (`nmap`, `imap`, `vmap`, `nnoremap`, etc.).

**VimEventType enum** (all values — needed when adding new events or handling them in `VimEditorControl`):
`ModeChanged`, `TextChanged`, `CursorMoved`, `SelectionChanged`, `SaveRequested`, `QuitRequested`, `OpenFileRequested`, `NewTabRequested`, `SplitRequested`, `NextTabRequested`, `PrevTabRequested`, `CloseTabRequested`, `ViewportAlignRequested`, `StatusMessage`, `SearchResultChanged`, `CommandLineChanged`

### Editor.Controls (net9.0-windows, WPF)

`VimEditorControl` is the public-facing `UserControl`. It owns a `VimEngine` instance and bridges WPF key events to `VimEngine.ProcessKey`, then processes the returned `VimEvent` list to update the UI. It includes extensive IME (Input Method Editor) support for international text input.

**Rendering:** `EditorCanvas` extends `FrameworkElement` and overrides `OnRender(DrawingContext)` — it does **not** use a `ScrollViewer` (passing Infinity to a FrameworkElement crashes). All scrolling is handled internally via `_scrollOffsetY`/`_scrollOffsetX`. `MeasureOverride` must clamp infinite sizes to finite fallback values.

Key events are translated from `System.Windows.Input.Key` → vim key strings in `GetVimKey(Key, bool shift)`. In Normal/Visual mode all printable keys are captured here; in Insert mode `TextCompositionEventArgs.Text` is used instead.

**Theme:** `EditorTheme` (in `Editor.Controls.Themes`) holds all colors. `EditorTheme.Dracula` is the default. Pass a theme instance to `VimEditorControl.SetTheme(EditorTheme)`. The built-in presets are **static, therefore shared**, so their brushes are frozen (`EditorTheme.Shared()`): an unfrozen `Brush` belongs to the thread whose touch ran the static initializer, and a host with a second UI thread (a detached window, a test host) then dies with "the calling thread cannot access this object" the moment it paints.

**Keep the UI thread free.** The host's UI thread is the human's; anything the editor can do elsewhere, it should.
- **`TextBuffer.GetText()` is cached per `Version`** (same idiom as `IsModified`). The join is O(document) and LOH-sized for a real source file, and hosts ask for the *same* version repeatedly (session capture, diagnostics, "does disk still match", `didChange`). Every mutation bumps `Version`, so nothing goes stale; add a mutation and it must go through `MarkModified`/`SetText` like the rest.
- **Opening a file has an off-thread half.** `PreparedFileLoad.Prepare(path)` does the `.editorconfig` walk, the read, encoding/binary detection, decoding and line splitting, touching no engine state; `LoadFile(path, prepared)` / `LoadFileAsync(path)` install it. A preparation for another path is ignored, and an already-open buffer still wins over it. Hosts that must re-check their own state between the two halves (is this tab still open?) call `Prepare` themselves and use the two-argument `LoadFile`.
- **Never shape every line on a document-wide pass.** `GetVisualX`/`GetTextBoundaries` runs a WPF `TextFormatter` pass over the line, and for CJK text each run pays font-fallback resolution (~10µs/char). The no-wrap horizontal extent in `RebuildVisualLayout` used to call it for every line: a 2900-line Japanese Markdown opened in a no-wrap editor (Loomo's side-by-side diff) blocked the UI thread for 3.6s. It now sums the per-char width cache (`EstimateLineExtent`, never under the exact width — tabs count as a full tab stop); exact shaping stays limited to lines actually rendered.
- **Syntax is re-tokenized from the changed line only.** Every built-in language implements `ILineStateSyntaxLanguage` (`Syntax/LineStateSyntax.cs`): one line is tokenized from *that line + the state carried in from the line above* (block comment, multi-line string…), and `Tokenize(lines)` is `LineStateTokenizer.TokenizeAll` so the full and incremental paths are the same code. `SyntaxEngine.Tokenize` diffs the new line array against its own copy of the previous one (content, not array identity), re-tokenizes from the first changed line and stops once the carried-in state matches the old one inside the unchanged tail. **`Invalidate()` must not drop that baseline** — the engine calls it on every edit, and doing so once made every keystroke re-tokenize the whole file. A host language (Loomo replaces C# with its own) that only implements `ISyntaxLanguage` still works but pays a whole-file tokenize per keystroke (7500-line `.cs`: ~30ms). The line state must have value equality (a `record struct`); a language that needs to look *ahead* or at the whole document cannot use this contract. Bracket guides follow the same pattern (`BracketGuideIndex`, an immutable linked stack of open brackets per line start).
- **The canvas draws in three layers, and line text is drawn once.** `EditorCanvas.TextDrawingCache.cs`: the element's own `OnRender` is the *under* layer (backgrounds, selection, highlights, gutter), `_textLayer` holds one resident `DrawingVisual` per visible text row, and `_overlayLayer` is everything that used to be drawn after the text (cursor, squiggles, popups, scrollbars) — the old single-pass z-order, split. A row's glyphs are built once per `(line string, token array, wrap segment)` *by reference* and re-validated against semantic tokens, tag-decorating diagnostics, line number, theme, typeface/size and DPI; vertical scrolling only moves the row (`Offset`). Horizontal position is baked into the row's content, and **each wrap segment gets its own drawing**: sharing one glyph run between rows lets WPF realize all of them at the first row's sub-pixel phase, so pixels depended on scroll history. Lines that are drawn with column-shifted positions (Markdown table alignment, IME composition, `:s` preview, minified long lines) go through `DrawLineText` every frame. Line numbers and CodeLens labels are cached by `(text, brush[, scale])`. `LayeredRenderingTests` compares a canvas that went through edits/scrolls/theme and font changes with a freshly built one pixel-for-pixel — when adding an input to a line's appearance, add it to the validation in `GetLineTextDrawing` and a case there.
- **`ScrollChanged` means the offset moved.** `EnsureCursorVisible` raises it only when it actually scrolled and raises `CursorRevealedInPlace` otherwise; hosts sync previews on `ViewportScrolled`, which used to fire for every `j`. Subscribers that react to the caret itself (hover/data tip dismissal, IME candidate window) listen to both.
- **Don't force layout on the key path.** `UpdateLayout()` runs the whole window's layout synchronously — including the canvas the same keystroke just invalidated — so it rendered twice per key (the breadcrumb did this). `ArrangeOverride` rebuilds the visual-line layout only when the text width or gutter width changed; content changes rebuild it at their own setter.
- Anything added on the per-keystroke path belongs on a background thread or a debounce — see the Loomo design docs §31.12 / §31.14 / §31.15 / §31.20 for what that cost looked like when it was not.

### Editor.Controls.Defaults (net9.0-windows)

Reusable implementations a host can inject: the Git service, the LSP process/client, and `VimEditorControlDefaults.CreateOptions()`. This repository ships no host application — windows, tabs, panes, dialogs and session files are the host's job (Loomo is the main one; try changes there with `-p:UseLocalEditor=true`).

## Adding a New Vim Command

1. **Normal mode motion** — add a case to `MotionEngine.Calculate(string, CursorPosition, int)` and handle the resulting `Motion` in `VimEngine.ExecuteNormalCommand`.
2. **Normal mode action** — add a `case "x":` branch directly in `VimEngine.ExecuteNormalCommand`.
3. **Ex command** — add a branch in `ExCommandProcessor.Execute`. Return `new ExResult(true, null, VimEvent.XxxRequested(...))` to communicate with the host app.
4. **New VimEvent type** — add to the `VimEventType` enum in `VimEvent.cs`, add a factory method and record subclass, then handle it in `VimEditorControl.ProcessVimEvents`.

## LSP (Language Server Protocol)

**The editor does not own an LSP session — the host does.** The split is "processes and protocol are
workspace-scoped, UI state is view-scoped":

- **`Editor.Core/Lsp/`** — the contracts. `ILspWorkspace` (the host's session: server pooling,
  `initialize`, document reference counting, `workspace/symbol`, workspace diagnostics, call/type
  hierarchy), `ILspDocument` (one handle on one open URI — document-scope requests + `didChange`),
  `ILspServerAdmin` (write access to the extension→server table), plus `ILspClient`, `LspModels`,
  `LspServerDef`/`LspServerEntry`/`LspExtensions`. Pure .NET, no WPF.
- **`Editor.Controls/Lsp/`** — `IEditorLspView` and `LspViewBridge`: one per `VimEditorControl`,
  holding **only** view state (completion / signature-help / code-action popups, breadcrumb, folding,
  inlay hints, semantic tokens, highlights) over a single `ILspDocument` handle. Without a workspace
  the same class runs with no document, answering only from `HostLanguageProviders` (the `Host*Provider` options).
- **`Editor.Controls.Defaults/Lsp/`** — reusable protocol parts a host implementation builds on:
  `LspProcess` (JSON-RPC 2.0 over stdio), `LspClient` (implements `ILspClient`), `JobObject`.

Enable LSP by passing `VimEditorControlOptions.LspWorkspace` (and `LspServerAdmin` for the `:Lsp*`
commands). `VimEditorControlDefaults.CreateOptions()` deliberately supplies **neither** — a standalone
editor runs with LSP off, because a session needs workspace roots and a process lifetime policy that
only a host can define.

**Threading contract:** `ILspWorkspace` / `ILspDocument` events fire on **background threads** (the
JSON-RPC read loop). Marshalling to a dispatcher is the subscriber's job — `LspViewBridge` is what does
it for the control, and every member/event of `IEditorLspView` is dispatcher-thread only.

**Sending is off the UI thread too, and `didChange` is coalesced.** `LspProcess` owns a second background
thread (`LspStdin`); callers only push onto `OutgoingMessageQueue` and return. Serialization *and* the pipe
write happen there, so a server that is slow to read its stdin (Roslyn re-analyses on every change) can never
block a keystroke — one queue, so **enqueue order is delivery order**. `didChange` goes through the overload
that takes a `Func<object?>` plus a coalesce key: the body is built **just before it is sent**, and a pending
change for the same document is replaced by the newer one, so overtaken versions are never even serialized
(a 300KB `.cs` cost 1.6–4ms of UI thread per keystroke before this). The diff is taken against *the last text
actually sent* — updated inside that same deferred factory — so skipping versions cannot desync the server.
Replacement **keeps the queue position**: move it to the back and a completion request queued in between would
reach the server ahead of the text it is about to be answered against. `DropCoalesceKey` is called around
`didOpen`/`didClose` so a reopen never folds into the old entry.

**Code actions / refactorings.** A code action is *not* just `{title, kind, edit}` — `edit` is usually absent:
Roslyn returns `data` only and builds the edit in `codeAction/resolve`, tsserver returns a `command` whose edit
comes back as a **server-initiated `workspace/applyEdit`**. So `LspCodeAction` carries `Command` + `RawJson`
(the untouched server JSON — `data` is server-private and must be echoed back verbatim), and applying one means
resolve-then-edit or execute-then-await-applyEdit. `ILspClient.ApplyEditRequested` is that inbound path; it fires
on the read thread and **the server is blocked until the handler returns** (`LspProcess.ServerRequestHandler`).
`GetCodeActionsAsync` takes a **range** and `only` — a bare position never surfaces Extract Method.
`LspWorkspaceEdit.FileOperations` carries `documentChanges`' create/rename/delete; dropping them makes
"extract to a new file" silently do nothing. Kinds are a dotted hierarchy — compare with
`LspCodeActionKinds.Matches`, not `==`. The client capabilities that make all of this arrive at all
(`codeActionLiteralSupport`, `resolveSupport`, `dataSupport`, `workspace.applyEdit`) are declared in
`LspClient.InitializeAsync`. Host-side design: Loomo `docs/設計/32-リファクタリング.md` (§32).

**Applying an edit the host owns:** `WorkspaceEditRequestedEventArgs` carries `Handled`, `Error` **and
`Cancelled`**. A host that asks the user (an edit preview, a confirmation) and is told "no" sets `Cancelled`,
not `Error` — the editor then leaves the current buffer untouched and reports "cancelled", where an `Error`
would have been reported as `Code action 'X' failed: …`, i.e. the user's own decision handed back as a
failure.

**Hover info (mouse):** resting the mouse on an identifier pops up its type and summary — the Rider/VS
tooltip. `Rendering/EditorCanvas.TextHover.cs` only decides *which word the pointer is on*
(`TextHoverChanged`; it hit-tests the text itself because `HitTest` rounds a point past end-of-line back
onto the last column) and `VimEditorControl.HoverInfo.cs` owns the dwell timer, the request and the popup.
The body is the **same** `IEditorLspView.RequestHoverAsync` path as `K` — server `textDocument/hover`, else
the host's `HostHoverProvider` — with the diagnostics covering that position (`EditorCanvas.DiagnosticsAt`)
listed first, and under them a **lightbulb** — pressing it opens that diagnostic's quick fixes inside the same
popup, and clicking one applies it. The fixes are **fetched on that press, never on hover**: the host's
`HostCodeActionProvider` has no cancellation parameter, so hovering would leave one uncancellable Roslyn/LSP
computation per squiggle behind as the mouse sweeps a file (same reason Loomo fills its own Quick Fix submenu
on `SubmenuOpened`). While the request is out the popup says so, and an empty answer says "no fixes" rather
than leaving a bulb that does nothing. Fixes come from the **same** `CollectQuickFixesAsync` as Alt+Enter (host
`HostCodeActionProvider` first, then LSP `only: ["quickfix"]` over the **diagnostic's own range**) and apply
through the same `ApplyCodeActionAsync`, so there is one path, not two. Servers do **not** honour `only` reliably
(a C# server returned "extract method" for an unused-variable warning), so `Editor.Core/Lsp/HoverFixSelection.cs`
keeps quickfix/fixAll kinds plus kind-less actions, puts `IsPreferred` first and caps the list. The bulb stays
collapsed by default: someone hovering to read a type should not get a stack of rewrites in their face.
Servers answer in **Markdown**, so `Editor.Core/Text/HoverMarkdown.cs` (pure, tested) splits it
into code / text / rule blocks and `Rendering/HoverContentBuilder.cs` renders them, running code fences
through the editor's own `SyntaxEngine` so a signature is coloured like code. Off switch:
`VimEditorControlOptions.HoverInfoEnabled` / `HoverInfoDelayMs` (runtime: `VimEditorControl.HoverInfoEnabled`).

**What is pressable inside the popup must be a `Hyperlink`.** The bulb and the fix rows were a `Border`
inside a `BlockUIContainer` — hit-testable, unit-tested, and **never once clickable with a real mouse**: a
`FlowDocumentScrollViewer` with `IsSelectionEnabled` gives the document's selection layer the mouse first, so
an embedded element never even sees `MouseEnter` (no hover highlight either — that was the tell). The tests
clicked it with `RaiseEvent`, which bypasses input routing entirely, so they stayed green. The selection layer
does route to `Hyperlink`, so that is what the rows are now (verified with a real mouse in Loomo). A hit test
proves layout, not input.

**A diagnostic is more than a sentence, and the editor used to keep only the sentence.** One
`LspDiagnosticParser` (`Editor.Core/Lsp/LspModels.cs`) reads every diagnostic — push
(`publishDiagnostics`) and pull (`textDocument/diagnostic`) both go through it. They were two parsers and
**the pull one dropped `code`**, so C# (Roslyn answers pull) showed a bare message with no `Roslyn(IDE0005)`
to search for. It now also keeps `codeDescription.href` (the rule's page) and `tags`.

**Tags are a kind, not a severity, and they change the drawing.** `DiagnosticTag.Unnecessary` means
"removing this changes nothing" (an unused using, unreachable code) — drawn **faded, with no squiggle**,
because a wavy underline next to real ones reads as an error (a user did read "using is unnecessary" as
one). `Deprecated` is struck through. The split is a pure function, `Editor.Core/Lsp/DiagnosticDecorations.cs`
(`DrawsSquiggle` / `ForLine`): Roslyn merges a run of unnecessary usings into **one wide range**, so the
decoration has to be clipped per line. Not applied while IME composition is in the line, whose columns do not
match the buffer's.

**The message is the conclusion; the reason lives in the host.** "Using ディレクティブは必要ありません" is
correct but never says *why* — that this file's using duplicates a `global using` in `GlobalUsings.cs`. Only
the host holds the project, so `VimEditorControlOptions.HostDiagnosticExplanationProvider`
`(path, text, diagnostic, ct) → string?` lets it add one muted line under the message. It is asked **after**
the popup is up and re-renders when it answers — waiting on a host's Roslyn pass before showing anything would
delay the explanation it is meant to add. `HoverCopyText` takes the same explanations, so what is shown and
what is copied stay identical. Host-supplied diagnostics (`EditorDiagnostic`) carry `Code`, `HelpLink` and
`Tags` too, so a fallback analyzer's diagnostic looks the same as a server's.

**Latency is the dwell, not the server** (measured with `SK0YA_EDITOR_IDE_DIAG=1`, which logs
`shown: dwell X + request Y + build Z` and the LSP/host split to `%TEMP%\editor-lsp-debug.log`). A warm
Roslyn answers hover in **3–55ms** and the popup builds in **4–83ms**, so at the old 400ms dwell **77–98% of
the wait was the dwell itself**; the default is now **250ms**. The cold first hover is a different animal —
**5.5s**, all of it Roslyn loading the solution — and no dwell change touches it, so a request still
outstanding after 300ms puts up a 「説明を取得しています…」 popup rather than dead air. Because
`RequestHoverAsync` has **no cancellation** (a started host computation cannot be stopped), a shorter dwell
must not be allowed to stack work: the dwell tick re-arms instead of firing while `_hoverRequestInFlight`,
capping it at one in-flight request.
Distinct from the debug **DataTip** (`VimEditorControl.Debug.cs`), which evaluates a *value* while stopped.

**Pinning (📌 / `Ctrl+Shift+K`) and copying (📋 / `Ctrl+Shift+C`).** The popup used to close on *every*
one of: a keystroke, window deactivation, the pointer leaving it, a scroll, a click. Each is a **guess**
that the reader is done — and together they made the thing impossible to **screenshot**, because
Win+Shift+S and PrintScreen are themselves a keystroke plus a deactivation. Pinning suspends the guess:
while pinned only `Escape` (and pressing 📌 again) closes it, and `OnCanvasTextHoverChanged` stops
replacing it when the mouse moves to another word. So the split is **`HideHoverInfo()` = really close**
(Escape, `LoadFile`, unload, theme change, applying a fix) vs **`HideHoverInfoUnlessPinned()` = the guess**
— every "probably done" path must call the second one, or the pin silently does nothing there.
Both marks are **`Collapsed` until the pointer enters the popup**: they reserve no width, and by the time
a capture happens the mouse has left, so **they are not in the picture**.

**The popup body is a `FlowDocument` in a `FlowDocumentScrollViewer`, not a `StackPanel` of `TextBlock`s** —
`TextBlock` cannot be selected in WPF, so the text was readable but not extractable (a signature had to be
retyped). `HoverContentBuilder.Build` therefore returns a `FlowDocument`: prose and **code fences are
`Paragraph`s** (so the signature — the thing most worth taking — is inside the selection), while the
**lightbulb, fix rows and separators stay `Border`s inside `BlockUIContainer`**, which keeps their look and
their click handlers. The viewer must be **`Focusable=true`**: WPF text selection only starts once the control can take focus, so
with `Focusable=false` a drag selects **nothing, silently** — no exception, no warning, and no test goes red
(measured: false → empty, true → the text; `FlowDocument.ColumnWidth` is irrelevant, that was the wrong
suspect). Keyboard focus still belongs to the buffer, so it is only *borrowed*: `ReturnFocusToBuffer` hands it
back on `PreviewMouseLeftButtonUp` (posted at `Background` priority — returning it inline pre-empts the
selection being finalized) and again in `HideHoverInfo`. That is safe because **the selection survives losing
focus**, opening the popup steals nothing (the `Popup` itself is `Focusable=false`), and window activation is
never taken — but only with **`IsInactiveSelectionHighlightEnabled = true`**: WPF's default drops the
selection *highlight* the instant focus leaves, while keeping `Selection.Text`, so the range silently stops
being visible on mouse-up (measured: selection-coloured pixels 4032 → 0, and → 4032 with the flag on).
Watching `Selection.Text` cannot catch that; a selection you cannot see is barely a selection.
`SelectionOpacity` is pinned to 1.0 too, since the theme's `SelectionBg` already carries its own alpha and
the default 0.4 washes it out. `Viewer_IsFocusable_OrDraggingSelectsNothing` guards the invariant; `HoverSelectionTests` also
covers a real `VisualTreeHelper.HitTest` on a fix row (a synthetic `RaiseEvent` would pass even if the viewer
swallowed input). Because focus lives in the buffer, **plain `Ctrl+C` is taken only while the popup has a
selection**, otherwise it falls through to yank. Closing rules had to
learn about dragging too: `MouseLeave` is ignored while the left button is down, and a `MouseLeftButtonUp`
closes only when it was a real click (moved ≤ 3px) with nothing selected — otherwise a drag-select ended by
destroying its own selection. The popup has its own **right-click menu** (copy / select all / pin / close),
built fresh per click through the same `CreateThemedMenu` as the buffer's, and assigned to **both** the
viewer and the border (whichever is the innermost owner under the pointer). A `ContextMenu` opens and stays
open fine inside a `Popup` — what killed it was this side: the menu appearing fires the popup's `MouseLeave`,
so the hold must be taken on `PreviewMouseRightButtonDown`, **before** the menu opens; waiting for
`menu.Opened` is already too late and the popup takes the menu down with it. Hence
`HideHoverInfoUnlessPinned` became **`HideHoverInfoUnlessHeld`** — held = pinned **or** menu open — with a
400ms guard timer that releases the hold if no menu actually opened. The `Paragraph` code block loses the old `CornerRadius`; that is the price of
being selectable. 📋 copies via `Editor.Core/Text/HoverCopyText.cs` (pure, tested) — the **selection if there
is one**, else the whole popup in the **same order it is shown** (diagnostics → signature → prose, no fence
markers, rules dropped). It also owns `Origin()`, so the displayed and copied spelling of `Roslyn(CS0219)`
cannot drift.

**Key bindings:**
- `K` (Normal mode) — hover info in the same popup (it used to be one status-bar line, which showed
  nothing but the ```` ```csharp ```` fence for Markdown servers)
- `Ctrl+Shift+K` — pin / unpin the open hover popup (pinned: only `Escape` closes it)
- `Ctrl+Shift+C` — copy the open hover popup's text (the selection if there is one, else all of it)
- `Ctrl+C` — same, but only while the hover popup has a selection; otherwise it stays yank
  (all three are live **only while the popup is open**, so they take nothing away from editing)
- `Ctrl+Space` (Insert mode) — trigger completion popup
- `↓`/`Ctrl+N`, `↑`/`Ctrl+P` — navigate completion list
- `Tab`/`Enter` — insert selected completion item
- `Escape` — dismiss completion

**Server table & user configuration:** the extension→server map is **not** in this repo. It belongs to
the host, reached through `ILspServerAdmin`, because the executable is inseparable from the things a
host owns anyway (install commands, PATH detection, the settings UI). There is no `LspServerRegistry`
and no process-wide default — a "compatibility factory that news up an instance per access" is exactly
the trap that produced three divergent registries before this was split.

**Managing servers (user-facing, ex commands):**
- `:Lsp` / `:LspList` — show the effective extension→command table (built-in / custom / removed).
- `:LspAdd <ext> <executable> [args...]` — register or replace a server (e.g. `:LspAdd .zig zls`).
- `:LspRemove <ext>` — drop a custom server, or hide a built-in.
- `:LspReset <ext>` — discard user changes for an extension, restoring the built-in default.

These are an **input frontend only**: they delegate to the injected `ILspServerAdmin`, so they act on
the very table the host's settings UI and its `ILspWorkspace` use. With no admin injected they answer
"LSP: server configuration is not available in this host". Whether a change takes effect immediately
or on reopen is the host implementation's call.

**Diagnostics** are rendered as wavy underlines on `EditorCanvas`. Colors are defined on `EditorTheme` (`DiagnosticError`, `DiagnosticWarning`, `DiagnosticInfo`, `DiagnosticHint`).

## Plain (Vim-disabled) mode is a code editor, not a text box

With `VimEnabled = false` the engine routes every key to `ProcessPlainEditInput`. It used to accept only
Ctrl+Z/Y/C/X/V; it now carries the IDE keys a Rider/VS user expects (`VimEngineRuntime.PlainIdeKeys.cs`):
Ctrl+A, Ctrl+←/→ (+Shift), Ctrl+Home/End, Ctrl+Backspace/Delete, Ctrl+D (duplicate), Ctrl+/ (line comment),
Alt+Shift+↑/↓ (move lines), Ctrl+Shift+Z, Ctrl+X without selection (cut line), Shift+Enter / Ctrl+Alt+Enter,
smart Home, PageUp/PageDown. Rules: **each such command is its own undo step** (`BeginPlainCommand` — mixing it into
the typing run makes Ctrl+Z after Ctrl+D also eat the text typed before it); the control passes modifiers for
Enter/Backspace/Delete **only when Vim is off** (`PlainModifiers`), so Vim Insert behaviour is untouched; Alt+Enter
(Quick Fix) does not fire when Ctrl is also down. Ctrl+Click on an identifier (not a link) goes to definition in
every mode (`EditorCanvas.SymbolCtrlClicked`).

**Host completion comes in two flavours.** `HostCompletionProvider` is the fallback used when LSP returns nothing;
`HostSupplementalCompletionProvider` is **always merged** with the LSP result (Loomo's Live/Postfix templates).
Merging dedupes on label **and** kind (`CompletionMerge`). On accept, a TextEdit range that stops before the caret
on the caret line is extended to the caret — items are built at request time and the user keeps typing.

**`workspace/configuration`** is answered by `ILspClient.ConfigurationProvider` when the host sets one (Loomo does,
for Roslyn); otherwise every item is null as before. The client now declares `workspace.configuration`.

## Document formatting (`:Format`)

`:Format` (also the "Format Document" context-menu item) is handled by `VimEditorControl.HandleFormatDocumentAsync`. It is **not** LSP-only — many text-LSP servers (e.g. `marksman`) never implement `textDocument/formatting`, so there is a CLI-formatter layer alongside it:

**Range/selection formatting:** `:Format` accepts an ex range — `:'<,'>Format`, `:10,20Format`, `:%Format`. Pressing `:` in Visual mode prefills the line range, so selecting text and typing `:Format` formats just the selection ("Format Selection" in the context menu does the same). The range travels as `FormatDocumentRequestedEvent(StartLine, EndLine)` (0-based inclusive, null = whole document). LSP uses `textDocument/rangeFormatting` (`IEditorLspView.RequestRangeFormattingAsync`); when the server doesn't advertise `documentRangeFormattingProvider` the request is **refused rather than widened** to the whole document. CLI formatters are stdin→stdout over a whole document, so a range format feeds the formatter only the selected lines, dedented to column 0 and re-indented afterwards (otherwise the formatter flattens a nested block). That slicing lives in `Editor.Core/Formatting/LineRangeText.cs` (pure, tested in `LineRangeTextTests`).

- **`Editor.Core/Formatting/FormatterRegistry.cs`** — extension→CLI-formatter map (`FormatterDef(Executable, Args)`, **stdin→stdout** convention; `{file}` in `Args` is replaced with the current path). Pure .NET, no WPF. Has a `Default` factory + `ConfigureDefault(path)` and JSON persistence to `%APPDATA%/sk0ya.Editor/formatters.json`, but ships **no built-in active mappings**. It still carries the same host-ownership defect the LSP table was split out for (see the Loomo design docs §30.9) — a later change moves it to the host too.
- **`Editor.Core/Formatting/KnownFormatters.cs`** — suggestion-only candidate catalog per extension (prettier/dprint/black/rustfmt/gofmt/…), **never auto-activated**.
- **`Editor.Controls/Formatting/FormatterRunner.cs`** — runs the formatter as a one-shot child process (buffer → stdin, stdout → buffer, UTF-8/no-BOM, timeout). A non-zero exit or launch failure returns an error and leaves the buffer **untouched**. `IsOnPath` probes PATH (+PATHEXT).

Resolution order in `HandleFormatDocumentAsync`: (1) a configured CLI formatter for the extension **wins** over LSP; (2) else LSP `textDocument/formatting`; (3) else probe `KnownFormatters` candidates on PATH and, if one is installed, use **and register** it (persisted via the host's `ConfigureDefault` store). Newline style is preserved (CRLF restored if the formatter emitted bare LF).

**Managing formatters (ex commands):** `:Fmt` / `:FmtList`, `:FmtSet <ext> <executable> [args...]` (use `{file}` for the path, e.g. `:FmtSet .md prettier --stdin-filepath {file}`), `:FmtRemove <ext>`.

## Gutter columns (host-driven)

The gutter is laid out left→right as **blame | bulb | test | line number | fold | text**. The two host-driven
columns (quick-fix bulb, test) are **off by default and 0 px wide** until the host enables them, so a standalone
editor's layout is untouched. **Breakpoints have no column of their own** — they are drawn on top of the line
numbers (the number is suppressed on those lines), and only when line numbers are hidden do they fall back to a
dedicated leftmost column (`BpColWidth > 0` *only* in that case). Widths come from `EditorCanvas.GetGutterMetrics()` and hit-testing from
`Rendering/GutterHitTester.cs`, whose `Boundaries` record lists the columns in left→right order. Adding a column
means touching **four** places: `GetGutterMetrics`, `Boundaries` + the neighbouring `TryHit*` ranges (use
`GutterHitTester.LineNumberLeft`), the `Draw*` call in `OnRender`, and `GutterRenderer.DrawLineNumberAndFold`
(its signature plus the two x calculations inside it, which offset the line number text and the fold chevron).

- **Breakpoints** (`Rendering/EditorCanvas.Breakpoints.cs`, `VimEditorControl.Debug.cs`) — `SetBreakpointsEnabled`,
  `SetBreakpoints`, `SetExecutionLine`, `BreakpointToggled`, plus the DataTip hover bridge. The clickable band is
  the **line-number column**, so `TryClickBreakpointColumn`/the hover branch must bail out when breakpoints are
  disabled — otherwise they silently swallow every line-number click. Enabling breakpoints costs **0 px** of
  gutter width.
- **Test glyphs** (`Rendering/EditorCanvas.TestGlyphs.cs`, `VimEditorControl.TestGlyphs.cs`) — the gutter side of
  "run this test ▶ / here's its result". **Discovery, execution and pass/fail judgement are entirely the host's
  job**; the editor only draws a glyph on a line and reports clicks. `SetTestGlyphsEnabled(bool)`,
  `SetTestGlyphs(IReadOnlyList<EditorTestGlyph>)` (**full replace**; an empty list clears), and
  `event Action<int>? TestGlyphClicked` (0-based **buffer** line, raised only for lines that carry a glyph;
  a click anywhere in the column is swallowed rather than moving the caret). `EditorTestGlyph(int Line0,
  TestGlyphKind Kind, string? Tooltip = null)` with `TestGlyphKind` = `Run`/`Passed`/`Failed`/`Skipped`/`Running`;
  `Tooltip` is shown on hover and re-read on every `SetTestGlyphs`, so a `Running`→`Failed` swap under a
  motionless cursor updates the open tooltip instead of leaving the stale text. Glyph colors come from
  `EditorTheme` (`GitAdded`/`DiagnosticError`/`DiagnosticHint`/`DiagnosticWarning`/`LineNumberFg`); only the hover
  ring is a fixed translucent brush, because the gutter background and the current-line background are nearly the
  same in some themes.

- **Inline values** (`Rendering/EditorCanvas.InlineValues.cs`, `VimEditorControl.InlineValues.cs`) — faint italic
  text after the end of a line (a debugger's "x = 3, name = \"abc\"" while stopped, VS Code's Inline Values). Same
  ownership as test glyphs: **which values, on which lines, and when they go stale is the host's job**; the editor
  only paints. `SetInlineValues(IReadOnlyList<EditorInlineValue>)` is a **full replace** (empty clears; entries on
  the same line are joined with ", "; negative lines and empty text are ignored). `LoadFile` clears them (they are
  bound to line numbers only). Wrapped lines paint on the **last** visual row; a line that currently shows an inline
  suggestion skips its value so two kinds of ghost text never sit side by side.

- **Quick-fix bulb** (`Rendering/EditorCanvas.CodeActionBulb.cs`, `VimEditorControl.CodeActionBulb.cs`) — sits in
  the leftmost glyph margin (right of blame, where breakpoints used to be). The amber bulb says "there is a fix for this line" before anyone presses `Alt+Enter`. The canvas only draws
  the one line it is told about (`SetCodeActionBulbLine`) and reports clicks (`CodeActionBulbClicked`);
  **which** line lights up is decided in `VimEditorControl.CodeActionBulb.cs`, which probes
  `CollectQuickFixesAsync` — the same path as `Alt+Enter` and the hover bulb, so a bulb that yields nothing is
  impossible. The probe is debounced 250 ms, runs **only for lines that carry a diagnostic**, and is skipped when
  the (line, diagnostics generation) pair was already answered; a stale answer is dropped by token. Unlike the
  other two columns, the width is held while the bulb itself comes and goes with the caret — folding it away
  would shift the text sideways on every caret move.

Both columns skip wrapped continuation rows, so a glyph is drawn once per buffer line.

## Scrollbar diagnostic marks (overview ruler)

Diagnostics — LSP and host merged, whatever `SetDiagnostics` was given — are also projected onto the vertical
overlay scrollbar: one mark per line, worst severity wins, **no severity is dropped** (a `Hint`-level unused
`using` is invisible off-screen — faded text only helps where the text is), drawn **after** the thumb so the
problems where you currently are aren't the ones hidden. Colors come from the theme's
`DiagnosticError`/`Warning`/`Info`/`Hint`, so weight reads as color rather than as presence. Clicking a mark raises `DiagnosticMarkClicked`
(`VimEditorControl` turns it into a `JumpToLine`), and the mark is tested **before** the thumb/track drag in
`TryBeginScrollbarDrag`, otherwise the scroll gesture eats every mark click. The fold and the line↔track mapping
are pure functions in `Editor.Core/Lsp/DiagnosticOverviewMarks.cs` (`Build` / `TrackY` / `HitTest`), drawing is
`OverlayRenderer.DrawScrollbarDiagnosticMarks`, and the glue is `Rendering/EditorCanvas.DiagnosticMarks.cs`.
Nothing to enable; no vertical scrollbar (document fits on screen) means no marks.

Marks are placed on **visual rows**, not buffer lines — the thumb moves in visual rows (wraps, CodeLens rows,
diff spacers; folded lines excluded), so a buffer-line scale drifts from the thumb and from the diff marks in the
same bar. `Rendering/OverviewRowMap.cs` is the one buffer-line→row map both diagnostics and diff marks go through;
a line hidden in a fold maps to its fold header, so a folded change/problem moves to the header instead of
vanishing. **Diff marks** (`Rendering/DiffOverlayRenderer.cs`, side-by-side diff) are drawn **under** the thumb via
`OverlayRenderer.DrawScrollbars`' `drawUnderVerticalThumb` callback: a run of changed rows merges into one band, and
on top of the thumb an all-added file turns the track solid and hides the scroll position. Diagnostic marks stay
on top (they are thin).

**Host contract for test glyphs**, none of which the editor does for you:

- Glyphs are keyed by line number only, so they **do not follow inserted/deleted lines**. After any edit that
  shifts lines (and after a `TextChanged` burst settles) the host must re-send the whole list.
- `LoadFile` clears the glyphs, so switching documents in one control never shows the previous file's results;
  the host re-sends for the newly opened file.
- The column is **mouse-only** — there is deliberately no key binding, ex command or automation peer for it, and
  a screen reader sees nothing. That is a host responsibility: a host that offers "run the test at the caret"
  must expose it as its own command, and should treat the ▶ as a convenience on top, not the only route.

## Bracket pair guides (the line that connects `{` to `}`)

A faint vertical line runs from an opening bracket's line down to its closing bracket's line, and the
innermost pair the caret is inside is drawn brighter — the "which block am I in" cue, and distinct from
`MatchingBracketBackground`, which only highlights the two characters under/opposite the caret. On by
default; `set bracketguides` / `set bg` (`VimOptions.BracketGuides`) turns it off.

- **`Editor.Core/Editing/BracketGuides.cs`** (pure, tested) — `BracketGuideScanner.Build(lines, syntax)`
  walks the whole buffer once and returns every **multi-line** pair of `{}`/`()`/`[]`; single-line pairs
  get no guide. `ActiveIndex(guides, line, column)` picks the innermost pair containing the caret
  (the brackets themselves count as inside).
- **The column is measured, not counted.** A guide carries `AnchorLine`/`AnchorColumn` — *which character
  of which line* to measure — because tabs and full-width characters make a column number meaningless as
  an x. The anchor is the **closing** bracket when it is the first non-whitespace on its line (Allman and
  K&R both then line the guide up under the block's indent, which is what makes it read as connecting the
  two braces), otherwise the opening bracket's own column.
- **`BracketGuideSyntax`** says what is not code: line/block comment delimiters and whether `"`/`'` start
  a string. A `}` inside a string or comment must not be counted — one miscount shifts every guide below
  it. `VimEditorControl.BracketGuideSyntaxForCurrentLanguage()` builds it from the `SyntaxEngine`'s
  language, and turns **single quotes off for prose** (Markdown/HTML/XML/plain text), where an apostrophe
  is not a string.
- **`Editor.Controls/Rendering/BracketGuideLayout.cs`** — caches the scan **by the line array's
  reference** (a `TextBuffer` snapshot is a new array per edit, so reference equality is the version
  check) and turns the visible rows into screen-space segments. The open line gets the bottom half of its
  row and the close line the top half, so the line starts and stops at the brackets; wrapped rows use the
  line's last/first text row so a guide isn't dashed across the wrap, and CodeLens rows are skipped.
  `OverlayRenderer.DrawBracketGuides` only draws (active segments last, so they win an overlap).
- **Cost is paid once per edit, not per render** — but it is still on the keystroke path, so the scan
  bails out above `BracketGuideScanner.MaxCharacters` (400KB). Measured Release: 390KB / 15,900 lines =
  1.7ms, a 1,000-line file ≈ 0.1ms. Comparing the comment delimiters with a string compare **per
  character** cost 17ms on that same file; it now compares the first character first.

## Linked editing (rename the closing tag with the opening one)

VS Code's Linked Editing: in Insert/Replace mode, editing an HTML/XML/XAML/JSX tag name rewrites its pair
too. On by default; `set linkedediting` / `set lke` (`VimOptions.LinkedEditing`).

- **The engine owns it, after the keystroke.** `Engine/LinkedEditingController.cs` wraps `ProcessKey`,
  `ProcessKeyLiteral` and `FlushPendingMappings`: before the stroke it keeps only cheap things (buffer, `Version`,
  caret, caret line *reference*, line count); after it, it diffs the caret line. Because the pre-edit document is
  "today's buffer with the caret line put back", a session can start **post hoc** — which is what makes `ciw` /
  `cw` on a tag name link too, not just Insert typing. Any change of line count, caret line, non-Insert mode, or a
  `Version` that moved outside the session ends it.
- **Mirrors are written straight into the buffer with no undo snapshot.** The Insert session's entry snapshot
  (plain mode: the edit run's) is the undo unit, so one `u` restores both tags.
- **`Editing/LinkedEditing.cs`** (pure, tested) — `LinkedRange`, `LinkedEditingRanges` (+ `None` = "asked, there
  are none"), `LinkedEditingSession.Apply(line, old, new, caretHint)`: the diff is pulled toward the pre-edit caret
  so `dd`→`ddd` is unambiguous; an edit outside the primary range or a name that fails the server's `wordPattern`
  (default: tag-name chars, empty allowed mid-`ciw`) ends linking.
- **Ranges come from the host first, then a fallback.** `VimEngine.LinkedEditingRangeProvider(line, col, version)`
  is synchronous: `VimEditorControl.LinkedEditing.cs` **prefetches** `textDocument/linkedEditingRange` when the caret
  rests on a tag name (120ms debounce) and keys the answer to the buffer `Version`, so the keystroke path never waits
  on a server. With no answer, `Editing/MarkupTagPairFinder.cs` scans the document once (comments, CDATA, `<?…?>`,
  quoted attribute values, HTML raw-text `script`/`style`, void elements, self-closing tags) — markup extensions only
  (`DialectFor`); JSX/TSX are server-only because `a < b` and generics are not tags. It runs at session *start*
  only, bails above 400KB, and an unpaired tag being typed is negatively cached until the caret leaves it.
- LSP plumbing: `ILspClient.SupportsLinkedEditingRange` / `GetLinkedEditingRangesAsync`,
  `ILspDocument.ServerSupportsLinkedEditingRange` / `RequestLinkedEditingRangesAsync` (default members — a host
  that does not implement them just gets the fallback), `LspLinkedEditingRangesParser`.
- Suspended while multi-cursor is active (`LinkedEditingSuspended`); the live ranges are outlined by
  `EditorCanvas.LinkedEditing.cs`.

## Host-restorable folds and caret-line blame

- **Folds survive a host restore** through `GetClosedFolds()` / `RestoreClosedFolds(folds)` (`VimEditorControl.InlineValues.cs`).
  `LoadFile` clears folds, so the host calls restore *after* loading. Manual folds (`IsManual`, e.g. `zf`) are recreated on the
  spot; server folds are remembered in `FoldManager._pendingClosed` and closed by the **first** `SetLspRanges` that reports the
  same range — creating them up front would double up with the server's ranges, and applying the pending set on later responses
  would re-close a fold the human just opened.
- **Caret-line blame** (`ShowCaretLineBlame`, `VimEditorControl.CaretBlame.cs`) draws `author, date · summary` at the end of the
  caret line via `EditorCanvas.SetLineAnnotation` (same painter as inline values, lighter). Blame is loaded once per open/save in
  `RefreshGitDiffAsync`, never on caret moves, and is hidden while the buffer has unsaved edits (blame line numbers describe the
  saved version). Not drawn on a line that already shows an inline value or an inline suggestion.

## Side-by-side diff hosting (read-only, diff decorations)

A host can put two `VimEditorControl`s side by side as a diff editor (Loomo's Diff pane does). The editor
does not compute diffs or pair lines — it only offers what a host needs to draw one
(`VimEditorControl.DiffView.cs`):

- **`IsReadOnly`** (`VimEngine.IsReadOnly`): movement, selection, yank and search work; anything that changes
  text answers E21. It is enforced at the entry checks (`BlockedReadOnly`, shared with binary buffers) **and**
  as a catch-all in `EditTransactionService`: a transaction that changed the text while read-only is rolled
  back. Paths that deliberately skip the entry check (Ex commands, insert input) would otherwise slip through —
  `:%d` / `:s` / `:normal` are not individually guarded. Host replacement (`SetText`, `OpenVirtualDocument`)
  is not blocked.
- **`SetDiffDecorations(DiffDecorations)`**: per-line Added/Removed background plus **spacer rows**
  (`SpacersBefore[bufferLine] = count`; a key ≥ line count goes after the last line). Spacers are virtual rows
  exactly like CodeLens rows (`VisualLineSegment.IsSpacer`; `IsVirtualRow` covers both) — no text, no caret,
  uniform row height, so "row i" stays `i * LineHeight` and two editors with matching spacers scroll in
  lockstep by copying pixel offsets (`VerticalOffset` / `ScrollToOffset`). When adding code that walks
  `_visualLines`, skip `IsVirtualRow`, not just `IsCodeLens`.
- Linewise registers go to the clipboard **with a trailing newline**, and clipboard text ending in a newline
  reads back as linewise (Vim's rule). Separate editors have separate registers, so cross-editor `yy`/`p`
  only works through the clipboard — without this it pasted mid-line.

## Adding Syntax Highlighting for a New Language

Implement `ILineStateSyntaxLanguage` (in `Editor.Core.Syntax`) and register the type in `SyntaxLanguageRegistry`. Write only what is specific to the language: a `LineState` record struct for what carries over to the next line (block comment, multi-line string…) and a `Scan(ref LineScanner s, ref LineState state)` that is passed to `LineScanner.Run`. `LineScanner` owns the reading itself — `LineComment`, `Continue`/`Open` (ranges that may span lines), `Quoted`, `Number`, `KeywordOrName`… each returns true when it consumed a token. `GoSyntax` is the shortest complete example. Don't hand-write another `IndexOf("*/")` loop.

## Filetype Edit Assists (smart Enter/Tab)

Filetype-aware editing aids live in `Editor.Core/Editing/` (pure .NET, no WPF):

- **`IEditAssist`** — `AppliesTo(filePath)` + `OnEnter(EditContext)` / `OnTab(EditContext, shift)` (each returning an `EditResult` = `Handled` + new `Cursor`) + `OpenLinePrefix(EditContext, above)` (the prefix to seed an `o`/`O`-opened line, or `null`). `EditAssistBase` declines every hook so implementations override only what they need. The assist mutates `EditContext.Buffer` in place and returns the new caret.
- **`EditAssistRegistry`** — resolves the first assist that applies to a file; `Default` is the process-wide singleton used by `VimEngine`. Add an assist with `Register(...)` (most-recently-registered wins).
- **`MarkdownEditAssist`** — `.md`/`.markdown`: Enter (and `o`/`O`) continues the current list item (`-`/`*`/`+`, or next ordinal for `1.`/`1)`; `O` keeps the ordinal) preserving indent; an empty item on Enter clears the marker (exits the list); Tab/Shift+Tab indent/outdent the list item even with no text yet.

`VimEngine` calls the resolved assist in `InsertNewline` (Enter), `TryEditAssistTab` (Tab), and `OpenLineBelow`/`OpenLineAbove` (`o`/`O`), falling back to default behaviour when the assist declines. The Enter/Tab path covers both Vim Insert mode and the plain (Vim-disabled) edit mode. **To add smart editing for a new filetype, implement `IEditAssist` and register it — no `VimEngine` changes needed.**

## Inline suggestions (ghost text)

The prediction shown in faint text ahead of the caret, accepted with **Tab** (whole line) or **Ctrl+Right**
(one word). `set inlinesuggest` / `set isg` turns it off; on by default.

- **`Editor.Core/Completion/`** (pure, no WPF) — `InlineSuggestion` (the text to insert at the caret, plus
  where it came from; `FirstLine` and `NextWordLength()` are the two ways it gets accepted) and
  **`BufferLinePredictor.Predict(lines, line, column)`**, which answers from *earlier lines of the same
  buffer*: it takes the caret line's text as the clue and returns the rest of the nearest line that starts the
  same way, searching outward from the caret and stopping at the first hit (so it never walks the whole file,
  and the only allocation is slicing the one line it keeps). It deliberately stays quiet — caret not at
  end of line, clue under 3 characters, no match within `SearchRadius` → nothing. **A wrong suggestion
  lingering in faint text is worse than no suggestion**, which is why the "don't show" conditions carry most
  of the tests.
- **`VimEditorControl.InlineSuggestion.cs`** — the state machine. Suggestions appear only in Insert mode,
  at end of line, with no completion popup, no active snippet, and no multi-cursor: each of those also wants
  Tab, and overlapping them makes it unreadable which one will take it. A keystroke that matches the first
  character of the live suggestion just trims that character instead of recomputing (the suggestion shrinks
  in place rather than flickering). Everything else restarts a 120ms debounce.
- **Host provider** — `VimEditorControlOptions.InlineSuggestionProvider` takes
  `(InlineSuggestionContext, CancellationToken) -> Task<InlineSuggestion?>`, for a host that has something
  smarter (a local LLM, say). The built-in prediction is shown **first** and the host's answer replaces it
  when it arrives, so a slow provider never leaves a gap; stale answers are dropped by generation + caret
  check, and a provider that throws is ignored rather than allowed to disturb typing.
- **Rendering** — `EditorCanvas.SetInlineSuggestion(text, line, column)`, drawn at `PushOpacity` over the
  theme's own foreground (a fixed grey disappears in light themes and shouts in dark ones). The canvas
  refuses to draw when the caret has left the anchor, so a caret move that skips the control's own paths
  (a mouse click, say) can't leave faint text stranded.

## Clipboard Image Paste (Markdown)

Pasting into a `.md`/`.markdown` file while the system clipboard holds an **image** saves the image to disk and inserts a Markdown link (`![alt](path)`) instead of pasting text. Triggered by `p`/`P` (Normal mode) or `Ctrl+V` (Insert mode); non-image pastes and non-Markdown files fall through to the normal paste path.

- **`Editor.Core/Editing/ImagePasteOptions.cs`** (pure, no WPF) — the configurable rules: `Directory` (save folder relative to the Markdown file, default `images`), `FileName` (default `{filename}-{datetime}.png`), and `AltText`. `Resolve(markdownPath, timestamp, fileExists)` computes the `ImagePasteTarget(AbsolutePath, LinkPath, AltText)`. Template placeholders: `{filename}` (Markdown stem), `{date}`, `{time}`, `{datetime}`, `{seq}` (uniquifying counter). Without `{seq}`, a taken name gets a `-N` suffix.
- **`Editor.Controls/ImagePasteHandler.cs`** (WPF) — reads the clipboard image (prefers a raw `PNG` payload, else re-encodes the DIB via `PngBitmapEncoder`), writes the file, returns the link text. Owns an `ImagePasteOptions`.
- **Wiring** — `VimEditorControl.TryHandleImagePaste` intercepts the paste keystroke at the top of `ProcessKey` and calls `VimEngine.PasteText(text, after)` (public; undo + events, backed by `ClipboardEditOps.PasteRawText`). **Config API:** set `VimEditorControlOptions.ImagePasteOptions` at construction, or mutate `VimEditorControl.ImagePasteOptions` at runtime.

## Tests

Tests live in `tests/Editor.Core.Tests/`. Key files: `VimEngineTests.cs` (core vim ops), `TextBufferTests.cs` (buffer mutations), `ExCommandProcessorTests.cs` (`:` commands), `MarkdownEditAssistTests.cs` (edit assists).

Test naming convention: `Subject_Behavior()` (e.g. `DD_DeletesLine`). Engine tests use a `CreateEngine(string text, VimConfig? config = null)` factory helper that returns a configured `VimEngine` with the given initial text. Assertions check `engine.Mode`, `engine.Cursor`, `engine.CurrentBuffer.GetText()`, and event lists via `events.Any(e => e.Type == VimEventType.X)`.
