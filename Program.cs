using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MuseDesktop;

internal static class Program
{
    private const string MutexName = "Local\\MuseDesktop_SingleInstance_v3";
    private const string PipeName = "MuseDesktop_IPC_v3";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            if (!Console.IsOutputRedirected)
            {
                AttachConsole(-1);
            }
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            return SelfTest.RunAsync().GetAwaiter().GetResult();
        }

        int snapshotIndex = Array.FindIndex(args, a => a.Equals("--ui-snapshot", StringComparison.OrdinalIgnoreCase));
        if (snapshotIndex >= 0)
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            string outDir = snapshotIndex + 1 < args.Length ? args[snapshotIndex + 1] : Path.Combine(Path.GetTempPath(), "MuseUiSnapshot");
            return UiSnapshot.Run(outDir);
        }

        if (args.Length > 0 && args[0].Equals("task", StringComparison.OrdinalIgnoreCase))
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
            return LocalTaskRunner.RunCliAsync(args).GetAwaiter().GetResult();
        }

        // "Muse.exe --exit" asks a running Muse to quit for real (used by scripts\install-local.ps1 before updating).
        bool exitRequest = args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            TrySignalExistingInstance(exitRequest ? "EXIT" : "ACTIVATE");
            return 0;
        }
        if (exitRequest)
        {
            return 0; // nothing is running, so there is nothing to close
        }

        ApplicationConfiguration.Initialize();
        using var mainForm = new MainForm();
        using var ipcStop = new CancellationTokenSource();
        _ = Task.Run(() => RunIpcServerAsync(mainForm, ipcStop.Token));

        Application.Run(mainForm);
        ipcStop.Cancel();
        return 0;
    }

    private static void TrySignalExistingInstance(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(command);
        }
        catch { }
    }

    private static async Task RunIpcServerAsync(MainForm form, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server);
                string? line = await reader.ReadLineAsync(ct);
                if (string.Equals(line, "ACTIVATE", StringComparison.OrdinalIgnoreCase))
                {
                    form.ActivateFromExternalInstance();
                }
                else if (string.Equals(line, "EXIT", StringComparison.OrdinalIgnoreCase))
                {
                    form.ExitFromExternalInstance();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }
}
