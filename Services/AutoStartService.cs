using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;

namespace NetFlowLite.Services;

/// <summary>
/// 权限检测与 Windows 任务计划程序开机静默自启服务（最高权限运行，免开机弹 UAC）。
/// </summary>
public static class AutoStartService
{
    public const string TaskName = "NetFlowLiteAutoStart";

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 以管理员权限重新启动当前应用（触发一次 UAC）。
    /// </summary>
    public static bool RestartAsAdministrator(string? extraArgs = null)
    {
        string? exePath = GetCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = extraArgs ?? string.Empty,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            // 用户取消 UAC 确认框
            return false;
        }
    }

    /// <summary>
    /// 查询任务计划程序中是否已配置开机自启任务。
    /// </summary>
    public static bool IsAutoStartEnabled()
    {
        var (exitCode, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
        return exitCode == 0;
    }

    /// <summary>
    /// 启用或禁用“用户登录时以最高权限静默启动”的计划任务。
    /// </summary>
    public static (bool Success, string Message) SetAutoStart(bool enable)
    {
        if (!IsRunningAsAdministrator())
        {
            return (false, "修改最高权限开机自启需要管理员权限，请先点击顶部“以管理员重启”。");
        }

        if (enable)
        {
            string? exePath = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
                return (false, "无法获取当前可执行文件路径。");

            // 使用 /RL HIGHEST + --minimized 实现开机登录时静默以管理员权限托盘启动，不弹 UAC
            string taskRun = $"\\\"{exePath}\\\" --minimized";
            string args = $"/Create /TN \"{TaskName}\" /SC ONLOGON /RL HIGHEST /TR \"{taskRun}\" /F";
            var (exitCode, output) = RunSchtasks(args);

            return exitCode == 0
                ? (true, "已开启开机自启动（登录后将静默以最高权限驻留托盘）。")
                : (false, $"创建自启任务失败：{output}");
        }
        else
        {
            if (!IsAutoStartEnabled())
                return (true, "开机自启动已关闭。");

            var (exitCode, output) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
            return exitCode == 0
                ? (true, "已关闭开机自启动。")
                : (false, $"删除自启任务失败：{output}");
        }
    }

    private static string? GetCurrentExecutablePath()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            string? fileName = current.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(fileName))
                return fileName;
        }
        catch
        {
            // 回退至程序集路径
        }

        return Assembly.GetEntryAssembly()?.Location ?? Assembly.GetExecutingAssembly().Location;
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return (-1, "无法启动 schtasks.exe");

            // 并行读取 StandardError 与 StandardOutput，避免输出缓冲区满时发生父子进程死锁
            var stderrTask = Task.Run(() => proc.StandardError.ReadToEnd());
            string stdout = proc.StandardOutput.ReadToEnd();
            bool exited = proc.WaitForExit(5000);
            string stderr = stderrTask.Wait(1000) ? stderrTask.Result : string.Empty;

            if (!exited)
            {
                try { proc.Kill(); } catch { }
                return (-1, "schtasks.exe 执行超时");
            }

            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            return (proc.ExitCode, combined);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
