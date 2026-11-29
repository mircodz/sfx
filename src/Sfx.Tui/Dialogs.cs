using Cellar.Primitives;
using Cellar.Text;
using Cellar.Widgets;
using Prompt = Cellar.Widgets.CommandLine;

namespace Sfx.Tui;

/// <summary>What the screen says and asks: messages in the footer, and lists, questions, forms and confirmations over the page.</summary>
internal sealed class Dialogs(App app, Prompt line)
{
    private (DateTime At, string Text)? _lastError;

    public StatusLine Status => line.Status;

    public void Post(Action action) => app.Post(action);

    public void Info(string text) => Status.Show(StyledText.Of(text), StatusLevel.Info);

    public void Warn(string text) => Status.Show(StyledText.Of(text), StatusLevel.Warning);

    public StyledText Error(string text)
    {
        _lastError = (DateTime.Now, text);
        var message = StyledText.Of(text);
        Status.ShowError(message);
        return message;
    }

    /// <summary>Says <paramref name="text"/> in the footer until <see cref="Clear"/>.</summary>
    public StyledText Say(string text)
    {
        var message = StyledText.Of(text);
        Status.Show(message, StatusLevel.Info, Timeout.InfiniteTimeSpan);
        return message;
    }

    /// <summary>Clears what <see cref="Say"/> said, unless something else has been said since.</summary>
    public void Clear(StyledText said)
    {
        if (ReferenceEquals(Status.Message?.Text, said))
        {
            Status.Dismiss();
        }
    }

    /// <summary>
    /// Loads something off the UI thread, saying <paramref name="title"/> meanwhile, then hands it to <paramref name="then"/>
    /// on the UI thread; a failure is shown as an error instead, then <paramref name="failed"/> runs.
    /// </summary>
    public void Load<T>(string title, Func<CancellationToken, Task<T>> load, Action<T> then, Action? failed = null)
    {
        var loading = Say(title + "…");
        _ = Task.Run(async () =>
        {
            try
            {
                var value = await load(CancellationToken.None);
                Post(() =>
                {
                    Clear(loading);
                    then(value);
                });
            }
            catch (Exception ex)
            {
                Post(() =>
                {
                    Error($"{title}: {ex.GetBaseException().Message}");
                    failed?.Invoke();
                });
            }
        });
    }

    /// <summary>A searchable list, with the question in the footer while it's open.</summary>
    public void Pick(string title, IReadOnlyList<Choice> choices)
    {
        var question = Say(title);
        var palette = new CommandPalette(choices.Select(choice => new Command(choice.Title, choice.Pick, choice.Subtitle ?? "")));
        var overlay = new Overlay(palette)
        {
            Placement = OverlayPlacement.Top,
            WidthPercent = 60,
            Height = Math.Min(choices.Count + 4, Math.Max(8, app.Size.Height - 4)),
            Margin = 3,
            Modal = true,
            ScrimOpacity = 0.4,
        };
        // Runs after the choice, which may have opened a confirmation; only this list is closed.
        void Close()
        {
            app.RemoveOverlay(overlay);
            Clear(question);
        }
        palette.OnAfterRun = Close;
        palette.OnCancel = Close;
        app.PushOverlay(overlay);
    }

    /// <summary>One value, asked in the footer; Enter only goes through once <paramref name="validate"/> (if any) returns null.</summary>
    public void Ask(string label, string initial, Func<string, string?>? validate, Action<string> submit) =>
        line.Ask(label, initial, validate, text => submit(text.Trim()));

    public void Form(string title, IReadOnlyList<FormField> fields, bool allowUnchanged, Action submitted)
    {
        var dialog = FormDialog.Show(app, $" {title} ", fields, _ => submitted(), width: Math.Min(app.Size.Width - 4, Math.Max(60, app.Size.Width * 60 / 100)));
        dialog.Form.AllowEmptySubmit = allowUnchanged;
    }

    public void Confirm(ConfirmDialog dialog, Action<ConfirmResult> answered) =>
        ConfirmDialog.Show(app, dialog, answered, Math.Max(44, app.Size.Width * 60 / 100));

    /// <summary><c>!</c>: the last error, whole, however long; the status line only has room for its start.</summary>
    public void ShowLastError()
    {
        if (_lastError is not { } error)
        {
            Info("no errors so far");
            return;
        }

        var viewer = new TextViewer($"{error.At:HH:mm:ss}\n\n{error.Text}") { Wrap = true, SearchPrompt = false };
        var panel = new Panel(viewer, " last error · esc closes ") { BorderStyle = BorderStyle.Rounded };
        var width = Math.Max(40, app.Size.Width * 70 / 100);
        var lines = error.Text.Split('\n').Sum(line => Math.Max(1, (line.Length + width - 5) / Math.Max(1, width - 4))) + 2;
        app.PushOverlay(new Overlay(panel)
        {
            Width = width,
            Height = Math.Min(lines + 2, Math.Max(5, app.Size.Height - 4)),
            Modal = true,
            ScrimOpacity = 0.4,
        });
    }
}
