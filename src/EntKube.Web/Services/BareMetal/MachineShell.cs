using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// A machine EntKube signs in to over SSH: where it is, who EntKube is there, and the identity
/// the machine is expected to show. A null fingerprint means EntKube has not met it yet.
/// </summary>
public sealed record SshMachine(string Address, int Port, string User, string PrivateKey, string? Fingerprint);

/// <summary>
/// What a machine answered: the exit code of what was run, what it wrote, and the fingerprint
/// of the host key it showed. Exit code 255 means EntKube never got as far as running anything.
/// </summary>
public sealed record ShellAnswer(int ExitCode, string Output, string Error, string? Fingerprint = null)
{
    public bool Succeeded => ExitCode == 0;

    /// <summary>The most useful text for an operator: the error if there is one, else the output.</summary>
    public string Said => (Error.Trim().Length > 0 ? Error : Output).Trim();

    public static ShellAnswer Unreachable(string why) => new ShellAnswer(255, "", why);
}

/// <summary>
/// How EntKube works on a machine that runs a general-purpose Linux: it runs a script there as
/// root, and it carries a file to or from it. An interface so that everything the kubeadm
/// service decides can be tested against pretend machines.
/// </summary>
public interface IMachineShell
{
    /// <summary>Run a script on the machine as root and wait for it to end.</summary>
    Task<ShellAnswer> RunAsync(SshMachine machine, string script, TimeSpan timeout, CancellationToken ct);

    /// <summary>Fetch a file the machine's SSH user may read.</summary>
    Task<ShellAnswer> DownloadAsync(SshMachine machine, string remotePath, string localFile, CancellationToken ct);

    /// <summary>Put a file where the machine's SSH user may write.</summary>
    Task<ShellAnswer> UploadAsync(SshMachine machine, string localFile, string remotePath, CancellationToken ct);
}

/// <summary>
/// The real <see cref="IMachineShell"/>, over SSH.
///
/// A script travels on the connection's input, never on a command line: it can carry a join
/// token or a certificate key, and a command line is visible to every user of the machine.
///
/// The machine has to show the host key EntKube pinned. A machine EntKube has not met is
/// trusted the first time, and the caller pins what it showed; after that, anything else
/// answering on the address is refused before a single byte is sent to it.
/// </summary>
public sealed class SshMachineShell : IMachineShell
{
    // Whoever EntKube signs in as, the script runs as root: directly when that is who it is,
    // otherwise through sudo, which must not ask for a password.
    private const string AsRoot = "if [ \"$(id -u)\" = 0 ]; then exec bash -s; else exec sudo -n bash -s; fi";

    private static readonly TimeSpan ConnectWithin = TimeSpan.FromSeconds(20);

    public async Task<ShellAnswer> RunAsync(SshMachine machine, string script, TimeSpan timeout, CancellationToken ct)
    {
        string? shown = null;

        try
        {
            using SshClient client = new SshClient(ConnectionTo(machine));
            client.HostKeyReceived += (_, key) => shown = Judge(machine, key);
            await client.ConnectAsync(ct);

            using SshCommand command = client.CreateCommand(AsRoot);
            command.CommandTimeout = timeout;

            // Start the shell, hand it the script, and close the input so it knows that was all.

            Task running = command.ExecuteAsync(ct);

            using (Stream input = command.CreateInputStream())
            {
                byte[] bytes = Encoding.UTF8.GetBytes(script.ReplaceLineEndings("\n"));
                await input.WriteAsync(bytes, ct);
            }

            await running;

            return new ShellAnswer(command.ExitStatus ?? 255, command.Result, command.Error, shown);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ShellAnswer(255, "", Explain(ex, machine, timeout), shown);
        }
    }

    public Task<ShellAnswer> DownloadAsync(SshMachine machine, string remotePath, string localFile, CancellationToken ct) =>
        CarryAsync(machine, async sftp =>
        {
            await using FileStream local = new FileStream(localFile, FileMode.CreateNew, FileAccess.Write);
            await sftp.DownloadFileAsync(remotePath, local, ct);
        }, ct);

    public Task<ShellAnswer> UploadAsync(SshMachine machine, string localFile, string remotePath, CancellationToken ct) =>
        CarryAsync(machine, async sftp =>
        {
            await using FileStream local = File.OpenRead(localFile);
            await sftp.UploadFileAsync(local, remotePath, ct);
        }, ct);

    private static async Task<ShellAnswer> CarryAsync(SshMachine machine, Func<SftpClient, Task> carry, CancellationToken ct)
    {
        string? shown = null;

        try
        {
            using SftpClient sftp = new SftpClient(ConnectionTo(machine));
            sftp.HostKeyReceived += (_, key) => shown = Judge(machine, key);
            await sftp.ConnectAsync(ct);
            await carry(sftp);

            return new ShellAnswer(0, "", "", shown);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ShellAnswer(255, "", Explain(ex, machine, ConnectWithin), shown);
        }
    }

    /// <summary>
    /// The machine has shown its host key. Trust it when it is the one that was pinned, or when
    /// nothing is pinned yet. Returns the fingerprint it showed, written the way
    /// <c>ssh-keygen -l</c> writes it.
    /// </summary>
    private static string Judge(SshMachine machine, HostKeyEventArgs key)
    {
        string shown = "SHA256:" + key.FingerPrintSHA256;
        key.CanTrust = SshFingerprint.Matches(machine.Fingerprint, shown);
        return shown;
    }

    private static Renci.SshNet.ConnectionInfo ConnectionTo(SshMachine machine)
    {
        using MemoryStream keyText = new MemoryStream(Encoding.UTF8.GetBytes(machine.PrivateKey));
        PrivateKeyFile key = new PrivateKeyFile(keyText);

        return new Renci.SshNet.ConnectionInfo(machine.Address, machine.Port, machine.User, new PrivateKeyAuthenticationMethod(machine.User, key))
        {
            Timeout = ConnectWithin,
        };
    }

    /// <summary>Turn the library's exceptions into something an operator can act on.</summary>
    private static string Explain(Exception ex, SshMachine machine, TimeSpan timeout) => ex switch
    {
        SshAuthenticationException =>
            $"{machine.Address} refused the SSH key for {machine.User}. Check that its public half is in that user's authorized_keys on the machine.",

        SshConnectionException when machine.Fingerprint is not null && ex.Message.Contains("Key exchange", StringComparison.OrdinalIgnoreCase) =>
            $"The machine at {machine.Address} did not show the host key EntKube pinned for it ({machine.Fingerprint}). Nothing was sent to it. If the machine was reinstalled, remove it from the cluster and add it again.",

        SshConnectionException =>
            $"The SSH connection to {machine.Address}:{machine.Port} was refused or dropped: {ex.Message}",

        SshOperationTimeoutException or TimeoutException or OperationCanceledException =>
            $"{machine.Address} did not finish within {timeout.TotalSeconds:0} seconds.",

        System.Net.Sockets.SocketException =>
            $"Could not reach {machine.Address}:{machine.Port} over SSH: {ex.Message}",

        _ => $"SSH to {machine.Address} failed: {ex.Message}",
    };
}

/// <summary>How EntKube compares the host key a machine shows with the one it expects.</summary>
public static class SshFingerprint
{
    /// <summary>
    /// Is the fingerprint the machine showed the one that was expected? Nothing expected means
    /// this is the first meeting, which is allowed. An operator may have pasted the fingerprint
    /// with or without the "SHA256:" in front and with or without the padding at the end.
    /// </summary>
    public static bool Matches(string? expected, string shown)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        return string.Equals(Bare(expected), Bare(shown), StringComparison.Ordinal);
    }

    private static string Bare(string fingerprint)
    {
        string trimmed = fingerprint.Trim();

        if (trimmed.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["SHA256:".Length..];
        }

        return trimmed.TrimEnd('=');
    }
}
