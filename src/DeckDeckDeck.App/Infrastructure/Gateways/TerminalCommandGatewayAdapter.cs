// 역할: 파워셸(UTF-8 BOM 한글 호환)이나 명령 프롬프트(CMD)를 통해 사용자가 지정한 터미널 명령을 안전하게 실행하고 임시 스크립트·프로세스 핸들을 정리합니다.
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class TerminalCommandGatewayAdapter : ITerminalCommandGateway
{
    private static readonly Encoding CmdScriptEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding PowerShellScriptEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private readonly Func<ProcessStartInfo, Process?> _startProcess;
    private readonly string _tempDirectory;
    private int _staleSweepTriggered;

    public TerminalCommandGatewayAdapter()
        : this(Path.Combine(Path.GetTempPath(), "DeckDeckDeck", "commands"), Process.Start)
    {
    }

    public TerminalCommandGatewayAdapter(string tempDirectory)
        : this(tempDirectory, Process.Start)
    {
    }

    internal TerminalCommandGatewayAdapter(
        string tempDirectory,
        Func<ProcessStartInfo, Process?> startProcess)
    {
        _tempDirectory = tempDirectory;
        _startProcess = startProcess;
    }

    public bool TryExecute(
        string command,
        SnippetTerminalShell shell,
        bool runAsAdministrator,
        bool openTerminalWindow = false,
        string? workingDirectory = null)
    {
        var hasCommand = !string.IsNullOrWhiteSpace(command);
        if (!hasCommand && !openTerminalWindow)
        {
            return false;
        }

        if (!TryNormalizeWorkingDirectory(workingDirectory, out var normalizedWorkingDirectory))
        {
            return false;
        }

        string? scriptPath = null;
        if (hasCommand)
        {
            Directory.CreateDirectory(_tempDirectory);
            SweepStaleScriptsOnce();
            scriptPath = WriteScript(command, shell);
        }

        Process? process;
        try
        {
            process = _startProcess(
                CreateStartInfo(
                    scriptPath,
                    shell,
                    runAsAdministrator,
                    openTerminalWindow,
                    normalizedWorkingDirectory));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            if (scriptPath is not null)
            {
                TryDeleteFile(scriptPath);
            }

            return false;
        }

        if (scriptPath is not null)
        {
            DeleteScriptWhenProcessExits(process, scriptPath);
        }
        else
        {
            process?.Dispose();
        }

        return true;
    }

    private string WriteScript(string command, SnippetTerminalShell shell)
    {
        var isPowerShell = shell == SnippetTerminalShell.PowerShell;
        var extension = isPowerShell ? ".ps1" : ".cmd";
        var encoding = isPowerShell ? PowerShellScriptEncoding : CmdScriptEncoding;
        var scriptPath = Path.Combine(_tempDirectory, $"{Guid.NewGuid():N}{extension}");
        File.WriteAllText(scriptPath, command, encoding);

        return scriptPath;
    }

    private void SweepStaleScriptsOnce()
    {
        if (Interlocked.Exchange(ref _staleSweepTriggered, 1) != 0)
        {
            return;
        }

        var dir = _tempDirectory;
        _ = Task.Run(() =>
        {
            try
            {
                var cutoff = DateTime.UtcNow.AddHours(-24);
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (!file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                        && !file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        TryDeleteFile(file);
                    }
                }
            }
            catch
            {
                // Best-effort stale temp cleanup.
            }
        });
    }

    private static ProcessStartInfo CreateStartInfo(
        string? scriptPath,
        SnippetTerminalShell shell,
        bool runAsAdministrator,
        bool openTerminalWindow,
        string? workingDirectory)
    {
        var startInfo = shell == SnippetTerminalShell.PowerShell
            ? CreatePowerShellStartInfo(scriptPath, openTerminalWindow)
            : CreateCmdStartInfo(scriptPath, openTerminalWindow);

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        if (openTerminalWindow)
        {
            if (runAsAdministrator)
            {
                startInfo.UseShellExecute = true;
                startInfo.Verb = "runas";
                startInfo.WindowStyle = ProcessWindowStyle.Normal;
                return startInfo;
            }

            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = false;
            startInfo.WindowStyle = ProcessWindowStyle.Normal;
            return startInfo;
        }

        if (runAsAdministrator)
        {
            startInfo.UseShellExecute = true;
            startInfo.Verb = "runas";
            startInfo.WindowStyle = ProcessWindowStyle.Hidden;
            return startInfo;
        }

        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.WindowStyle = ProcessWindowStyle.Hidden;
        return startInfo;
    }

    private static ProcessStartInfo CreateCmdStartInfo(string? scriptPath, bool openTerminalWindow)
    {
        if (scriptPath is null)
        {
            return new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/d /k"
            };
        }

        var switchFlag = openTerminalWindow ? "/k" : "/c";
        return new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d {switchFlag} \"chcp 65001>nul & call {QuoteArgument(scriptPath)}\""
        };
    }

    private static ProcessStartInfo CreatePowerShellStartInfo(string? scriptPath, bool openTerminalWindow)
    {
        if (scriptPath is null)
        {
            return new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NoExit"
            };
        }

        var keepOpen = openTerminalWindow ? " -NoExit" : string.Empty;
        return new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass{keepOpen} -File {QuoteArgument(scriptPath)}"
        };
    }

    private static bool TryNormalizeWorkingDirectory(string? workingDirectory, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            normalized = null;
            return true;
        }

        var trimmed = workingDirectory.Trim();
        if (!Directory.Exists(trimmed))
        {
            normalized = null;
            return false;
        }

        normalized = trimmed;
        return true;
    }

    private static string QuoteArgument(string value)
    {
        return $"\"{value.Replace("\"", "\\\"")}\"";
    }

    private static void DeleteScriptWhenProcessExits(Process? process, string scriptPath)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            var disposed = 0;
            void Cleanup()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                TryDeleteFile(scriptPath);
                try { process.Dispose(); } catch { }
            }

            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Cleanup();
            if (process.HasExited)
            {
                Cleanup();
            }
        }
        catch
        {
            // 관리자 권한(runas) 자식 프로세스는 Exited 접근이 거부될 수 있으므로 핸들만 즉시 해제한다.
            try { process.Dispose(); } catch { }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }
}
