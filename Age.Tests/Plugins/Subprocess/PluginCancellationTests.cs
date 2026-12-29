using AgeSharp;
using AgeSharp.Crypto.Encodings;
using AgeSharp.Plugins.Protocol;
using Xunit;

namespace Age.Tests.Plugins.Subprocess;

/// <summary>
/// <see cref="IPluginCallbacks.CancellationToken"/> ends a plugin that does not answer: one that
/// waits for a touch that never comes, or that hangs.
/// </summary>
[Collection(ProcessPath.Collection)]
public sealed class PluginCancellationTests : IDisposable
{
    // Far less than the minute the planted plugin takes, and more than a busy machine needs.
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(20);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "agesharp-cancel-" + Guid.NewGuid().ToString("N"));
    private readonly string _name = "hung" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _originalPath = Environment.GetEnvironmentVariable("PATH") ?? "";

    public PluginCancellationTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("PATH", $"{_dir}{Path.PathSeparator}{_originalPath}");
        PlantPlugin();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _originalPath);

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the OS to reclaim.
        }
    }

    [Fact]
    public async Task ARecipientsPlugin_IsEnded()
    {
        var host = new Host();

        await CancelOnceStarted(host, () => Recipient(host).Wrap(new byte[16]));
    }

    // The plugin reads none of its input, so with many stanzas it is the request that blocks, not
    // the wait for an answer.
    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task AnIdentitysPlugin_IsEnded(int stanzas)
    {
        var host = new Host();
        var identity = PluginIdentity.Parse(new AgePlugin(_name).EncodeIdentity([]), host);
        var header = Enumerable.Repeat(new Stanza("some-type", ["argument"], new byte[500]), stanzas).ToArray();

        await CancelOnceStarted(host, () => identity.TryUnwrap(header, new byte[16]));
    }

    // Through the sets, as an app runs it: the cancellation is not taken for a failure of one
    // recipient, and the next one's plugin is not run.
    [Fact]
    public async Task NoOtherPluginIsRun()
    {
        var host = new Host();
        var to = new Recipients(Recipient(host), Recipient(host));

        await CancelOnceStarted(host, () => to.Encrypt("x"u8));

        Assert.Equal(1, Starts);
    }

    [Fact]
    public void CancelledBeforehand_ThePluginIsNotRun()
    {
        var host = new Host();
        host.Cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => Recipient(host).Wrap(new byte[16]));
        Assert.Equal(0, Starts);
    }

    [Fact]
    public async Task ANewToken_LetsTheSameRecipientBeUsedAgain()
    {
        var host = new Host();
        var recipient = Recipient(host);
        await CancelOnceStarted(host, () => recipient.Wrap(new byte[16]));

        host.Cancellation = new CancellationTokenSource();
        File.WriteAllText(Path.Combine(_dir, "answer-now"), "");

        Assert.Equal("hung-type", Assert.Single(recipient.Wrap(new byte[16])).Type);
    }

    // A host may cancel from the prompt itself; what the user typed then goes nowhere.
    [Fact]
    public void CancelledDuringAPrompt_TheSecretIsNotSent()
    {
        var host = new Host { CancelsWhenAsked = true };
        var sent = new StringWriter();
        var conn = new PluginConnection(new StringReader(""), sent, host.CancellationToken);

        var ex = Assert.Throws<OperationCanceledException>(() => PluginPrompts.Answer(conn, host, _name, "request-secret", [], []));

        Assert.Equal(host.CancellationToken, ex.CancellationToken);
        Assert.Empty(sent.ToString());
    }

    // --- Helpers ------------------------------------------------------------------------------

    private PluginRecipient Recipient(IPluginCallbacks host) =>
        PluginRecipient.Parse(Bech32.Encode($"age1{_name}", [1, 2, 3]), host);

    private int Starts => File.Exists(Started) ? File.ReadAllLines(Started).Length : 0;

    private string Started => Path.Combine(_dir, "started");

    // Open for as long as the process that the plugin started runs.
    private string Held => Path.Combine(_dir, "held");

    private async Task CancelOnceStarted<T>(Host host, Func<T> operation)
    {
        var running = Task.Factory.StartNew(operation, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Held) || running.IsCompleted, Promptly), "the plugin did not start");
        Assert.False(running.IsCompleted, "the operation ended by itself");

        host.Cancellation.Cancel();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() => running.WaitAsync(Promptly));
        Assert.Equal(host.CancellationToken, ex.CancellationToken);

        // The whole tree is gone. Only Windows refuses to open a file another process has open.
        if (OperatingSystem.IsWindows())
            Assert.True(SpinWait.SpinUntil(HeldIsFree, Promptly), "a process the plugin started is still running");
    }

    private bool HeldIsFree()
    {
        try
        {
            using var file = new FileStream(Held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // Starts another program that runs for a minute, and answers nothing until that ends; or
    // answers at once when there is a file named answer-now.
    private void PlantPlugin()
    {
        var answer = Path.Combine(_dir, "answer");
        File.WriteAllText(answer, "-> recipient-stanza 0 hung-type\nQUFBQQ\n-> done\n\n");

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(_dir, $"age-plugin-{_name}.CMD"),
                "@echo off\r\n" +
                $"echo started>>\"{Started}\"\r\n" +
                $"if not exist \"{_dir}\\answer-now\" ping -n 60 127.0.0.1 >\"{Held}\"\r\n" +
                $"type \"{answer}\"\r\n" +
                "more >nul\r\n");
            return;
        }

        var script = Path.Combine(_dir, $"age-plugin-{_name}");
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            $"echo started >>'{Started}'\n" +
            $"[ -e '{_dir}/answer-now' ] || sleep 60 >'{Held}'\n" +
            $"cat '{answer}'\n" +
            "cat >/dev/null\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private sealed class Host : IPluginCallbacks
    {
        public CancellationTokenSource Cancellation { get; set; } = new();
        public bool CancelsWhenAsked { get; init; }

        public CancellationToken CancellationToken => Cancellation.Token;

        public void DisplayMessage(string plugin, string message) { }
        public string? RequestValue(string plugin, string prompt) => null;

        public char[]? RequestSecret(string plugin, string prompt)
        {
            if (CancelsWhenAsked)
                Cancellation.Cancel();

            return "1234".ToCharArray();
        }

        public bool Confirm(string plugin, string message, string yes, string? no) => false;
    }
}
