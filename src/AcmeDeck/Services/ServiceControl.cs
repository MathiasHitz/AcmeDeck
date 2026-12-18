using System.Diagnostics;
using Microsoft.Win32;

namespace AcmeDeck.Services;

/// <summary>
/// Repairs the Windows service "Task Scheduler" (Schedule). Its start type cannot
/// be changed with sc.exe or the services console, only in the registry.
/// </summary>
public static class ServiceControl
{
    private const string ScheduleKey = @"SYSTEM\CurrentControlSet\Services\Schedule";

    public static void EnableTaskScheduler(bool setAutomatic)
    {
        if (setAutomatic)
        {
            using var key = Registry.LocalMachine.OpenSubKey(ScheduleKey, writable: true)
                            ?? throw new InvalidOperationException("The Task Scheduler service is not registered on this computer.");
            key.SetValue("Start", 2, RegistryValueKind.DWord); // 2 = automatic
        }
        // Fails with 1058 if the service was disabled when Windows started; the caller checks the result
        var psi = new ProcessStartInfo("sc.exe", "start Schedule") { UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(psi);
        process?.WaitForExit(20000);
        Thread.Sleep(1500);
    }
}
