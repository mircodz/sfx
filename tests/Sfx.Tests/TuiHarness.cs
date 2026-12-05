using System.Collections.Concurrent;
using System.Text;
using Cellar.Primitives;
using Cellar.Terminal;
using Cellar.Widgets;
using Sfx.Core;
using Sfx.Core.Auth;
using Sfx.Tui;

namespace Sfx.Tests;

/// <summary>A terminal whose keys are typed by the test.</summary>
internal sealed class FakeTerminal : ITerminal
{
    private readonly BlockingCollection<byte[]> _input = [];

    public ColorDepth ColorDepth => ColorDepth.TrueColor;
    public Size Size { get; set; } = new(120, 40);
    public event Action<Size>? Resized { add { } remove { } }
    public void EnterRawMode() { }
    public void LeaveRawMode() { }
    public void Write(string ansi) { }

    /// <summary>Keys as the terminal sends them: "\r" enter, "\x1b" escape, "\x7f" backspace, "\u001bf" alt+f.</summary>
    public void Type(string keys) => _input.Add(Encoding.UTF8.GetBytes(keys));

    public int ReadInput(Span<byte> buffer, TimeSpan timeout)
    {
        if (!_input.TryTake(out var bytes, timeout))
        {
            return 0;
        }
        bytes.CopyTo(buffer);
        return bytes.Length;
    }

    public void Dispose() { }
}

/// <summary>The terminal UI, on a <see cref="FakeCluster"/> unless said otherwise, its loop running, driven by typing.</summary>
internal sealed class TuiHarness : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfx-tui-").FullName;
    private readonly FakeTerminal _terminal = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public TuiHarness(FakeCluster cluster, bool readOnly = false, bool power = false)
        : this((
            app,
            store) => new Shell(app, cluster.Connection(readOnly, power), new SessionPool(new ClusterConnector(BuiltInAuth.Providers)), store, TimeSpan.Zero))
    {
    }

    /// <param name="shell">Makes the shell on the harness's terminal and its empty store.</param>
    public TuiHarness(Func<App, ContextStore, Shell> shell)
    {
        App = new App(_terminal);
        var store = ContextStore.Load(Path.Combine(_dir, "config.toml"));
        Shell = shell(App, store);
        LogPath = SfxHost.ActionLogPath(store);
        _loop = App.RunAsync(_stop.Token);
    }

    public App App { get; }

    public Shell Shell { get; }

    public string LogPath { get; }

    public string[] Log => File.Exists(LogPath) ? File.ReadAllLines(LogPath) : [];

    public void Type(string keys) => _terminal.Type(keys);

    /// <summary>Runs <paramref name="read"/> on the UI thread.</summary>
    public Task<T> Ui<T>(Func<T> read)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Post((Action)(() =>
        {
            try
            {
                done.SetResult(read());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }));
        return done.Task;
    }

    public Task Ui(Action act) => Ui(() =>
    {
        act();
        return true;
    });

    /// <summary>Waits until <paramref name="read"/>, asked on the UI thread, returns something.</summary>
    public async Task<T> Until<T>(Func<T?> read, string what)
        where T : class
    {
        for (var i = 0; i < 400; i++)
        {
            if (await Ui(read) is { } value)
            {
                return value;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Waited in vain for {what}.");
    }

    public Task Until(Func<bool> done, string what) => Until(() => done() ? "" : null, what);

    /// <summary>Waits for <typeparamref name="T"/> to open over the page.</summary>
    public Task<T> Dialog<T>()
        where T : Widget => Until(() => App.TopOverlay?.Content as T, typeof(T).Name);

    public Task<string> Message(string text) => Until(() => Shell.Message is { } m && m.Contains(text, StringComparison.Ordinal) ? m : null, $"'{text}'");

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
        App.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}
