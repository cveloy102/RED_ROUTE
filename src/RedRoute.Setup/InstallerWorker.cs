using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

// Resolve every native import from System32 only, never from the single-file extraction folder in %TEMP%.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RedRoute.Setup;

internal sealed class InstallerWorker
{
    public event Action<double, string>? ProgressChanged;
    public string LogPath { get; private set; } = "";
    private volatile bool cancelled;
    private long total, position;
    private double percent;
    private bool backwards;
    private string phase = "Подготавливаем установку…";
    public void Cancel() => cancelled = true;
    public void ResetCancellation() => cancelled = false;
    public uint Install(IntPtr owner)
    {
        total = position = 0; percent = 0;
        var account = InstallOwner.Resolve();
        var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RED_ROUTE", "Installer"); Directory.CreateDirectory(logs);
        LogPath = Path.Combine(logs, "install-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
        InstallerPayload payload;
        using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("RED_ROUTE.Payload.msi") ?? throw new InvalidOperationException("Installer payload missing"))
        {
            try
            {
                payload = InstallerPayload.Write(resource, Path.GetTempPath(), written =>
                {
                    ProgressChanged?.Invoke(resource.CanSeek ? written * 4.0 / resource.Length : 1, phase);
                    return !cancelled;
                });
            }
            catch (OperationCanceledException) { return 1602; }
        }
        // This process runs without administrator rights: the single-file host unpacks WPF's native DLLs into the
        // user's %TEMP%, and nothing loaded from there may ever run elevated. Windows Installer elevates by itself
        // and shows only its UAC prompt (INSTALLUILEVEL_NONE | INSTALLUILEVEL_UACONLY), owned by the setup window.
        using (payload)
        {
            ProgressChanged?.Invoke(5, phase);
            var callback = new Native.RecordHandler(OnMessage);
            var window = owner;
            var previousUi = Native.MsiSetInternalUI(0x2 | 0x200, ref window);
            Native.MsiEnableLog(0x3fff, LogPath, 2);
            var registered = Native.MsiSetExternalUIRecord(callback, 0x0507, IntPtr.Zero, out var previousCallback);
            if (registered != 0) throw new IOException("Cannot monitor Windows Installer");
            try { return Native.MsiInstallProduct(payload.Path, "REBOOT=ReallySuppress REDROUTEOWNER=" + account); }
            finally
            {
                var none = IntPtr.Zero;
                Native.MsiSetExternalUIRecord(previousCallback, 0, IntPtr.Zero, out _); Native.MsiSetInternalUI(previousUi, ref none); Native.MsiEnableLog(0, null, 0); GC.KeepAlive(callback);
            }
        }
    }
    private int OnMessage(IntPtr context, uint type, uint record)
    {
        if (cancelled) return 2; // IDCANCEL: let MSI roll back normally.
        try
        {
            var category = type & 0xff000000;
            if (category == 0x08000000)
            {
                var action = Native.ReadString(record, 1);
                phase = action switch
                {
                    "InstallFiles" => "Копируем файлы RED_ROUTE…", "InstallServices" => "Настраиваем службу VPN…",
                    "StartServices" => "Запускаем службу подключения…", "RemoveExistingProducts" => "Обновляем установленную версию…",
                    "RegisterProduct" or "PublishProduct" => "Завершаем установку…", _ => phase
                };
            }
            else if (category == 0x0a000000)
            {
                var kind = Native.MsiRecordGetInteger(record, 1); var ticks = Native.MsiRecordGetInteger(record, 2);
                if (kind == 0) { total = Math.Max(ticks, 1); backwards = Native.MsiRecordGetInteger(record, 3) == 1; position = backwards ? total : 0; }
                else if (kind == 2) position += backwards ? -ticks : ticks;
                else if (kind == 3) total += ticks;
                if (total > 0) percent = Math.Max(percent, Math.Clamp((backwards ? total - position : position) * 90.0 / total + 5, 5, 95));
            }
            ProgressChanged?.Invoke(Math.Max(5, percent), phase);
        }
        catch { /* An observer must not abort a successful MSI transaction. */ }
        return 0;
    }
    private static class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] public delegate int RecordHandler(IntPtr context, uint messageType, uint record);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)] public static extern uint MsiInstallProduct(string path, string commandLine);
        [DllImport("msi.dll")] public static extern uint MsiSetInternalUI(uint level, ref IntPtr window);
        [DllImport("msi.dll")] public static extern uint MsiSetExternalUIRecord(RecordHandler? handler, uint filter, IntPtr context, out RecordHandler? previous);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)] public static extern uint MsiEnableLog(uint mode, string? path, uint attributes);
        [DllImport("msi.dll")] public static extern int MsiRecordGetInteger(uint record, uint field);
        [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
        public static string ReadString(uint record, uint field) { var text = new StringBuilder(512); uint length = 511; return MsiRecordGetString(record, field, text, ref length) == 0 ? text.ToString() : ""; }
    }
}
