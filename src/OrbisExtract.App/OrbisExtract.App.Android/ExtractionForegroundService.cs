using System;
using Android.App;
using Android.Content;
using Android.Net.Wifi;
using Android.OS;

namespace OrbisExtract.App.Android;

/// <summary>
/// Mantém o processo do aplicativo em primeiro plano durante a extração.
/// O trabalho continua no fluxo existente (MainView é um singleton do processo e sobrevive
/// à recriação da Activity); este serviço impede que o Android trate o aplicativo como um
/// processo comum em segundo plano, mantém a CPU e o Wi-Fi ativos com a tela desligada e
/// encerra a extração de forma retomável quando o sistema impõe o limite de tempo.
/// </summary>
[Service(
    Name = "com.flugel.orbisextract.ExtractionForegroundService",
    Exported = false,
    ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeDataSync)]
public sealed class ExtractionForegroundService : Service
{
    private PowerManager.WakeLock? _wakeLock;
    private WifiManager.WifiLock? _wifiLock;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try
        {
            switch (intent?.Action)
            {
                case AndroidNotificationHelper.ActionStart:
                    if (!TryStartForeground())
                    {
                        StopSelf(startId);
                        break;
                    }
                    AcquireLocks();
                    break;
                case AndroidNotificationHelper.ActionTogglePause:
                    AndroidNotificationHelper.RequestTogglePause();
                    break;
                case AndroidNotificationHelper.ActionPause:
                    AndroidNotificationHelper.RequestPause();
                    break;
                case AndroidNotificationHelper.ActionResume:
                    AndroidNotificationHelper.RequestResume();
                    break;
                case AndroidNotificationHelper.ActionCancel:
                    AndroidNotificationHelper.RequestCancellation();
                    break;
                default:
                    // A restart without our intent has no job attached (state lives in the
                    // checkpoint); do not keep an empty foreground service alive.
                    StopSelf(startId);
                    break;
            }
        }
        catch (Exception ex)
        {
            // A notification action must never crash the extraction process.
            global::Android.Util.Log.Warn("OrbisExtract", $"Foreground service action failed: {ex.Message}");
        }
        return StartCommandResult.NotSticky;
    }

    private bool TryStartForeground()
    {
        try
        {
            StartForeground(AndroidNotificationHelper.NotificationId,
                AndroidNotificationHelper.BuildNotification(ApplicationContext ?? this, true));
            return true;
        }
        catch (Java.Lang.Exception ex)
        {
            // Android 12+ refuses to start a foreground service from the background
            // (ForegroundServiceStartNotAllowedException). The extraction continues while the
            // app is visible; the checkpoint makes it resumable if the process is stopped.
            global::Android.Util.Log.Warn("OrbisExtract", $"Foreground service not allowed: {ex.Message}");
            return false;
        }
    }

    private void AcquireLocks()
    {
        try
        {
            if (_wakeLock is null && GetSystemService(PowerService) is PowerManager power)
            {
                _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "OrbisExtract:extraction");
                _wakeLock?.SetReferenceCounted(false);
                // Bounded so a leaked lock cannot drain the battery indefinitely.
                _wakeLock?.Acquire((long)TimeSpan.FromHours(6).TotalMilliseconds);
            }
            if (_wifiLock is null && ApplicationContext?.GetSystemService(WifiService) is WifiManager wifi)
            {
#pragma warning disable CA1422 // Deprecated mode still honored; replaced by LowLatency on newer releases.
                _wifiLock = wifi.CreateWifiLock(global::Android.Net.WifiMode.FullHighPerf, "OrbisExtract:remote");
#pragma warning restore CA1422
                _wifiLock?.SetReferenceCounted(false);
                _wifiLock?.Acquire();
            }
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("OrbisExtract", $"Could not acquire wake locks: {ex.Message}");
        }
    }

    private void ReleaseLocks()
    {
        try { if (_wakeLock?.IsHeld == true) _wakeLock.Release(); } catch (Java.Lang.Exception) { }
        try { if (_wifiLock?.IsHeld == true) _wifiLock.Release(); } catch (Java.Lang.Exception) { }
        _wakeLock = null;
        _wifiLock = null;
    }

    public override void OnTimeout(int startId, global::Android.Content.PM.ForegroundService fgsType)
    {
        // Android 15 limits dataSync services. Stop within the grace period: cancellation saves
        // the checkpoint, so the user can resume without re-extracting completed files.
        AndroidNotificationHelper.RequestTimeLimitStop();
        ReleaseLocks();
        StopSelf(startId);
    }

    public override void OnDestroy()
    {
        ReleaseLocks();
        base.OnDestroy();
    }
}
