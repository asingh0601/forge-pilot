using System;
using System.Threading;
using System.Threading.Tasks;
using ForgePilot.Services.Completions;
using ForgePilot.VSExtension.Completions;
using ForgePilot.VSExtension.Options;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;

namespace ForgePilot.VSExtension.Commands;

/// <summary>
/// Asks Claude for a completion at the caret and inserts it.
///
/// <para><b>Why this command exists.</b> The MEF proposal source
/// (<c>ForgePilotProposalSource</c>) only answers
/// <c>ProposalScenario.ExplicitInvocation</c>, and that scenario reaches a
/// proposal source by exactly one route in Visual Studio: the editor's
/// <c>Edit.NextSuggestion</c> / <c>Edit.PreviousSuggestion</c> commands, whose
/// handler calls <c>InlineCompletionsInstance.ExecuteChangeSuggestionCommand</c>
/// → <c>GenerateAndDisplayProposal(..., ExplicitInvocation, '\0')</c>. That
/// handler's <c>GetCommandState</c> first checks
/// <c>InlineCompletionsInstance.IsEnabled</c>, so with VS's own inline
/// completions switched off nothing ever asks this extension for anything. A
/// feature reachable only through another feature's toggle, by a key most
/// users have never pressed, is a feature nobody can invoke — which is what
/// §12 of project-details.md recorded as "may be unreachable in practice".
/// This command is ForgePilot's own route in, and it does not depend on VS's
/// inline-completion machinery at all.</para>
///
/// <para><b>Why it inserts rather than previewing.</b> Ghost text is the
/// editor's to draw, and driving it from outside means registering a
/// <c>SuggestionProviderBase</c> and owning a suggestion session — a
/// substantial amount of code that cannot be exercised without a Visual Studio
/// instance. A completion the user explicitly asked for and waited several
/// seconds for is one they already decided they want; a single buffer edit is
/// one Ctrl+Z to undo. The ghost-text path stays intact for anyone who does
/// have VS inline completions enabled.</para>
/// </summary>
[VisualStudioContribution]
public class RequestCompletionCommand : Command
{
    public RequestCompletionCommand(VisualStudioExtensibility extensibility)
        : base(extensibility)
    {
    }

    public override CommandConfiguration CommandConfiguration => new("Request Claude Completion")
    {
        Placements = [CommandPlacement.KnownPlacements.ExtensionsMenu],
        Icon = new(ImageMoniker.KnownValues.IntellisenseLightBulb, IconSettings.IconAndText),
        TooltipText = "Ask Claude for a completion at the caret",

        // Alt+\ is the ecosystem's gesture for "give me an inline suggestion
        // now": VS Code binds editor.action.inlineSuggest.trigger to it, and
        // GitHub Copilot for Visual Studio uses the same chord. Visual Studio
        // itself ships no default Alt+\ binding, so this collides with nothing
        // in the box.
        //
        // Deliberately not Ctrl+Alt+<key>: Ctrl+Alt is AltGr on non-US
        // layouts, where it is how a backslash (and @, €, …) is typed in the
        // first place, so a Ctrl+Alt binding is unreachable or destructive for
        // those keyboards. A plain Alt modifier has no such problem.
        //
        // VK_OEM_5 is the physical backslash key on a US layout.
        Shortcuts = [new CommandShortcutConfiguration(ModifierKey.LeftAlt, Key.VK_OEM_5)],

        // Keeps the command greyed out unless a text editor has focus, so the
        // binding is inert everywhere it could not do anything anyway.
        EnabledWhen = ActivationConstraint.EditorContentType("text"),
    };

    public override async Task ExecuteCommandAsync(IClientContext context, CancellationToken cancellationToken)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        // The package owns the options page, and the enabled flag lives there.
        // Saying so beats silently doing nothing: a keybinding that appears
        // dead is exactly the failure this command was added to fix.
        if (!ForgePilotPackage.CompletionsEnabled)
        {
            SetStatus("Forge Pilot: inline completions are off — enable them in Tools → Options → Forge Pilot.");
            return;
        }

        var view = TryGetActiveTextView();
        if (view is null)
        {
            SetStatus("Forge Pilot: no active editor.");
            return;
        }

        var service = CompletionServiceHost.GetOrCreate();
        if (service is null || !service.IsConfigured)
        {
            SetStatus("Forge Pilot: completions are unavailable.");
            return;
        }

        var options = ForgePilotOptionsPage.ReadCompletionOptions();

        var caret = view.Caret.Position.BufferPosition;
        var snapshot = caret.Snapshot;

        if (snapshot.Length > options.MaxFileSizeBytes)
        {
            SetStatus("Forge Pilot: file is too large for completions.");
            return;
        }

        var completionContext = CompletionContext.FromDocument(
            snapshot.GetText(),
            caret.Position,
            TryGetFilePath(view),
            snapshot.ContentType?.TypeName ?? "");

        if (completionContext.IsTriviallyEmpty)
        {
            SetStatus("Forge Pilot: nothing to complete here.");
            return;
        }

        // The version the request was built against. The CLI round trip is
        // seconds long, so the buffer can easily have moved on; applying an
        // edit computed from a stale snapshot would insert the completion in
        // the wrong place.
        var requestedVersion = snapshot.Version.VersionNumber;
        var requestedOffset = caret.Position;

        SetStatus("Forge Pilot: asking Claude…");

        CompletionResult result;
        try
        {
            // Off the UI thread: the provider starts the CLI process
            // synchronously on a cold call, and that is a visible stall if it
            // happens on the message pump.
            result = await Task.Run(
                () => service.CompleteAsync(completionContext, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(CancellationToken.None);
            SetStatus($"Forge Pilot: completion failed — {ex.Message}");
            return;
        }

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        // Say which of these it was. Reporting a timeout as "no suggestion" is
        // what left users believing completions were broken when the request
        // had simply run out of time on a cold CLI.
        if (!result.HasText)
        {
            SetStatus(result.Status switch
            {
                CompletionStatus.Declined =>
                    "Forge Pilot: no suggestion — Claude had nothing to add here.",
                CompletionStatus.TimedOut =>
                    "Forge Pilot: Claude ran out of time. The CLI may still be starting up — try again in a moment.",
                CompletionStatus.Failed =>
                    "Forge Pilot: the Claude Code CLI failed. Check that it is installed and signed in.",
                CompletionStatus.Busy =>
                    "Forge Pilot: a completion is already running.",
                CompletionStatus.Cancelled =>
                    "Forge Pilot: completion cancelled.",
                _ => "Forge Pilot: no suggestion.",
            });
            return;
        }

        var completion = result.Text;

        var buffer = view.TextBuffer;
        if (buffer.CurrentSnapshot.Version.VersionNumber != requestedVersion)
        {
            SetStatus("Forge Pilot: the file changed while Claude was thinking — suggestion discarded.");
            return;
        }

        // One CreateEdit/Apply is one undo unit, so Ctrl+Z removes the whole
        // suggestion rather than unwinding it a token at a time.
        using (var edit = buffer.CreateEdit())
        {
            edit.Insert(requestedOffset, completion!);
            if (edit.Apply() is null)
            {
                SetStatus("Forge Pilot: could not insert the suggestion.");
                return;
            }
        }

        // Leave the caret after what was inserted, where the user would have
        // ended up had they typed it.
        var moved = new SnapshotPoint(
            buffer.CurrentSnapshot,
            Math.Min(requestedOffset + completion!.Length, buffer.CurrentSnapshot.Length));
        view.Caret.MoveTo(moved);
        view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(moved, 0));

        var (requests, hits) = CompletionServiceHost.GetUsage();
        SetStatus($"Forge Pilot: inserted a suggestion ({requests} requests, {hits} from cache this session).");

        // The provider recycles its process every 20 turns. Re-warm now rather
        // than letting the next request the user waits on pay for the restart.
        CompletionServiceHost.WarmUpIfRecycled();
    }

    /// <summary>
    /// The editor the caret is in, or null when the active window is not a
    /// text view (a designer, the solution explorer, a tool window).
    /// </summary>
    private static IWpfTextView? TryGetActiveTextView()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        try
        {
            if (ServiceProvider.GlobalProvider.GetService(typeof(SVsTextManager)) is not IVsTextManager manager)
                return null;

            // mustHaveFocus: the caret has to be where the user is looking, or
            // the completion lands in whatever file happened to be open last.
            if (manager.GetActiveView(1, null, out var vsTextView) != 0 || vsTextView is null)
                return null;

            if (ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) is not IComponentModel components)
                return null;

            var adapters = components.GetService<IVsEditorAdaptersFactoryService>();
            return adapters?.GetWpfTextView(vsTextView);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ForgePilot: could not resolve the active text view: {ex}");
            return null;
        }
    }

    private static string TryGetFilePath(ITextView view)
    {
        try
        {
            if (view.TextBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document))
                return document.FilePath ?? "";
        }
        catch
        {
            // Not every buffer is backed by a file.
        }
        return "";
    }

    /// <summary>
    /// Writes to the IDE status bar. This is the only feedback channel a
    /// keyboard-invoked command has: a completion takes seconds, and without
    /// it the keypress looks like nothing happened.
    /// </summary>
    private static void SetStatus(string text)
    {
        try
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ServiceProvider.GlobalProvider.GetService(typeof(SVsStatusbar)) is IVsStatusbar bar)
            {
                bar.FreezeOutput(0);
                bar.SetText(text);
            }
        }
        catch
        {
            // Status text is never worth failing the command for.
        }
    }
}
