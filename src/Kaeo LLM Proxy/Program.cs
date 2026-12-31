using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Security;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Serilog;
using Serilog.Events;

namespace Kaeo.LlmProxy;

internal static class Program
{
    private const string MutexName = "Global\\Kaeo.LlmProxy.SingleInstance";
    private static readonly string _appIconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "AppIcon.ico");

    /// <summary>
    /// Held as a static field so the GC does not finalize the mutex while the process is running.
    /// A local variable inside Main would be eligible for collection after its last use;
    /// keeping it rooted here ensures the single-instance lock is held for the full process lifetime.
    /// </summary>
    private static Mutex? _singleInstanceMutex;
    private static Icon? _applicationIcon;

    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.System);

        // Seed a crash-only logger before anything else can fail. Serilog is not configured until
        // TrayApplicationContext runs, so an exception in startup would otherwise have no sink at all.
        // The bootstrap settings read for the log directory are reused as the real settings so
        // AppSettings.Load only runs once.
        AppSettings settings = InitializeCrashLogger() ?? AppSettings.Load();

        // Surface ALL unhandled exceptions instead of silently swallowing them.
        //
        // These handlers are registered in every build, including Debug. Registering them only for
        // release meant a Debug session had no handler AND ran under UnhandledExceptionMode.
        // ThrowException, so an exception on the UI thread — most often in one of the many async void
        // event handlers — killed the process outright with nothing recorded anywhere. The debugger
        // breaks first when attached, which preserves the old debugging behavior, so there is nothing
        // lost by handling them here too.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportUnhandledException("UI thread", e.Exception, fatal: false);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            ReportUnhandledException("AppDomain", e.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ReportUnhandledException("Unobserved Task", e.Exception, fatal: false);
            e.SetObserved();
        };

        // Program owns the single shared AppDatabase for the whole process. It is passed into
        // TrayApplicationContext rather than created there so a second connection to the same
        // file can never exist. Opened before the single-instance check because the
        // AllowMultipleInstances preference lives in runtime settings; the database tolerates
        // concurrent instances (sharing-violation retries), so this is safe even when a second
        // instance is about to be turned away.
        using AppDatabase database = new(settings.Logging);
        settings.ApplyRuntimeSettings(database.LoadRuntimeSettings());

        // Single-instance lock (opt-out via "Allow multiple instances" in Settings; multiple
        // instances are allowed by default). Acquired before prompting for elevation so a second
        // instance never shows a UAC prompt only to be told the app is already running.
        if (!settings.AllowMultipleInstances && !TryAcquireSingleInstanceMutex())
            return;

        // Binding the proxy to anything other than "localhost" (e.g. 0.0.0.0 / a specific NIC IP)
        // requires the process to be elevated, because http.sys only grants non-elevated processes
        // free use of the loopback binding. When the user opts in via the "Run as administrator"
        // setting, re-launch ourselves elevated via a UAC prompt; if the prompt is declined we
        // simply continue non-elevated (localhost still works). This runs in debug builds too so
        // the option works when testing 0.0.0.0 from another machine during development.
        if (settings.RunAsAdministrator && !IsRunningAsAdministrator())
        {
            // Release the lock so the elevated child can acquire it; re-acquire if the user
            // declines the UAC prompt and this instance keeps running.
            ReleaseSingleInstanceMutex();
            if (TryRelaunchElevated())
                return;
            if (!settings.AllowMultipleInstances && !TryAcquireSingleInstanceMutex())
                return;
        }

#if DEBUG
        // Debug builds that stay non-elevated cannot bind to a non-loopback address (http.sys
        // denies them to unprivileged processes). Force the loopback address so the proxy can
        // start without administrator rights. The configured address is honoured only when the
        // user opted into "Run as administrator" AND the process is actually elevated (via the
        // re-launch above), so 0.0.0.0 can be tested from another machine.
        if (!settings.RunAsAdministrator || !IsRunningAsAdministrator())
            settings.ListenAddress = "localhost";
        Log.Information("Kaeo LLM Proxy starting in DEBUG configuration.");
#else
        Log.Information("Kaeo LLM Proxy starting in RELEASE configuration.");
#endif

        // Load mappings and credentials early so we can resolve the passphrase and decrypt
        // their secrets before the TrayApplicationContext starts the proxy.
        settings.ModelMappings = [.. database.LoadModelMappings()];
        settings.Flows = [.. database.LoadFlows()];
        settings.Credentials = [.. database.LoadCredentials()];
        ResolvePassphrase(settings);

        // Load user-registered modules (browse-to-import registry). A module that fails to load
        // records its error in the registry and never blocks startup of the host or other modules.
        ModuleHost moduleHost = new(database, settings);
        moduleHost.LoadRegisteredModules();

        // Import anything sitting in the Modules folder set in Settings (or the container's
        // KAEO_MODULE_SEED_DIRECTORY when no folder was chosen). Runs after the registry reload so
        // the first scan imports a folder and every later run recognises the rows and does nothing.
        // Blocking here is deliberate: the modules must be registered before the proxy starts so
        // their MCP tools are advertised on the first client connection. Task.Run keeps the work
        // off the UI thread's synchronization context, and a scan that throws is logged rather than
        // allowed to stop the proxy.
        string? moduleDirectory = ModuleSeeder.ResolveScanDirectory(settings.ModuleDirectory);
        if (!string.IsNullOrWhiteSpace(moduleDirectory))
        {
            try
            {
                Task.Run(() => ModuleSeeder.SeedAsync(moduleHost, moduleDirectory)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Scanning the Modules folder {Directory} failed; continuing", moduleDirectory);
            }
        }

        Application.Run(new TrayApplicationContext(settings, database, moduleHost));

        _applicationIcon?.Dispose();
        _applicationIcon = null;
    }

    /// <summary>
    /// Acquires the single-instance mutex. Returns false (after informing the user) when another
    /// instance already holds it.
    /// </summary>
    private static bool TryAcquireSingleInstanceMutex()
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (createdNew)
            return true;

        ReleaseSingleInstanceMutex();
        MessageBox.Show(
            "Kaeo LLM Proxy is already running.\n\n" +
            "Single-instance mode is enabled. Check the system tray for the existing instance.\n\n" +
            "To run multiple instances simultaneously, enable \"Allow multiple instances\" in the Settings tab " +
            "(Windows app or web dashboard).",
            "Already Running",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
        return false;
    }

    private static void ReleaseSingleInstanceMutex()
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not owned (acquisition failed); nothing to release.
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }

    /// <summary>
    /// Returns true when the current process is running with an elevated (Administrator) token.
    /// </summary>
    private static bool IsRunningAsAdministrator()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Attempts to re-launch the current executable elevated via a UAC prompt. Returns true when
    /// an elevated instance was started (the caller should exit the current non-elevated process).
    /// Returns false if the user declined the prompt or elevation could not be started, in which
    /// case the caller should continue running non-elevated.
    /// </summary>
    private static bool TryRelaunchElevated()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas",
                // ShellExecute defaults the elevated child's working directory to a system folder,
                // but this app resolves settings.jsonc and the Data folder relative to the CWD.
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
            };

            using var elevated = System.Diagnostics.Process.Start(startInfo);
            return elevated is not null;
        }
        catch (Win32Exception)
        {
            // The user declined the UAC prompt (ERROR_CANCELLED). Continue non-elevated.
            return false;
        }
    }

    /// <summary>
    /// Resolves the passphrase needed to decrypt encrypted credential secrets.
    /// Tries the stored <see cref="AppSettings.SecurityPassphrase"/> first; if absent or
    /// incorrect, prompts the user with an optional "remember" checkbox.
    /// </summary>
    private static void ResolvePassphrase(AppSettings settings)
    {
        bool hasEncrypted = settings.Credentials.Any(c => SecretProtector.HasAnyEncryptedSecret(c));
        bool isHashed = SecretProtector.IsHashedPassphrase(settings.SecurityPassphrase);
        bool isLegacy = !string.IsNullOrEmpty(settings.SecurityPassphrase) && !isHashed;

        if (!hasEncrypted && isHashed)
        {
            // No encrypted secrets yet; carry the hash forward for future saves.
            settings.RuntimePassphrase = SecretProtector.StripHashPrefix(settings.SecurityPassphrase!);
            return;
        }

        if (!hasEncrypted && isLegacy)
        {
            // Migrate legacy plaintext to hash without prompting (no encrypted data to break).
            string raw = settings.SecurityPassphrase!;
            settings.SecurityPassphrase = SecretProtector.HashPassphrase(raw);
            settings.RuntimePassphrase = SecretProtector.StripHashPrefix(settings.SecurityPassphrase);
            settings.Save();
            return;
        }

        if (!hasEncrypted)
        {
            settings.RuntimePassphrase = settings.SecurityPassphrase;
            return;
        }

        if (isHashed)
        {
            string hash = SecretProtector.StripHashPrefix(settings.SecurityPassphrase!);
            if (TryDecryptAllSecrets(settings, hash))
            {
                settings.RuntimePassphrase = hash;
                return;
            }

            Log.Warning("Stored passphrase hash could not decrypt secrets; prompting for new passphrase.");
            settings.SecurityPassphrase = null;
            settings.Save();
        }
        else if (isLegacy)
        {
            string raw = settings.SecurityPassphrase!;
            if (TryDecryptAllSecrets(settings, raw))
            {
                string hashed = SecretProtector.HashPassphrase(raw);
                settings.SecurityPassphrase = hashed;
                settings.RuntimePassphrase = SecretProtector.StripHashPrefix(hashed);
                Log.Information("Migrated SecurityPassphrase from plaintext to SHA-256 hash.");
                settings.Save();
                return;
            }

            settings.SecurityPassphrase = null;
            settings.Save();
        }

        while (true)
        {
            if (!PassphraseDialog.Prompt(
                    owner: null,
                    "One or more stored secrets are encrypted.\nEnter the passphrase to decrypt them.",
                    out string passphrase,
                    out bool remember))
            {
                return;
            }

            if (TryDecryptAllSecrets(settings, passphrase))
            {
                string hashed = SecretProtector.HashPassphrase(passphrase);
                settings.RuntimePassphrase = SecretProtector.StripHashPrefix(hashed);

                if (remember)
                {
                    settings.SecurityPassphrase = hashed;
                    settings.Save();
                }

                return;
            }

            MessageBox.Show(
                "The passphrase could not decrypt the stored secrets. Please try again.",
                "Invalid Passphrase",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }
    private static bool TryDecryptAllSecrets(AppSettings settings, string passphrase)
    {
        // First pass: verify all encrypted secrets can be decrypted (all-or-nothing).
        foreach (StoredCredential credential in settings.Credentials)
        {
            foreach (string? value in SecretProtector.EnumerateSecretMaterial(credential))
            {
                if (value is not null && SecretProtector.IsEncrypted(value)
                    && !SecretProtector.TryDecrypt(value, passphrase, out _))
                {
                    return false;
                }
            }
        }

        // Second pass: apply decryption.
        foreach (StoredCredential credential in settings.Credentials)
        {
            if (credential.Secret is not null && SecretProtector.IsEncrypted(credential.Secret))
                credential.Secret = SecretProtector.Decrypt(credential.Secret, passphrase);

            if (credential.PrivateKey is not null && SecretProtector.IsEncrypted(credential.PrivateKey))
                credential.PrivateKey = SecretProtector.Decrypt(credential.PrivateKey, passphrase);

            if (credential.Certificate is not null && SecretProtector.IsEncrypted(credential.Certificate))
                credential.Certificate = SecretProtector.Decrypt(credential.Certificate, passphrase);
        }

        return true;
    }

    /// <summary>
    /// Returns a single shared application icon. Callers must NOT dispose it; it is owned by
    /// Program and disposed once after Application.Run returns.
    /// </summary>
    internal static Icon GetApplicationIcon()
    {
        if (_applicationIcon is not null)
            return _applicationIcon;

        if (!File.Exists(_appIconPath))
            return SystemIcons.Application;

        try
        {
            _applicationIcon = new Icon(_appIconPath);
            return _applicationIcon;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not load application icon from {Path}", _appIconPath);
            return SystemIcons.Application;
        }
    }

    /// <summary>
    /// Records an unhandled exception to every channel available, then tells the user.
    /// </summary>
    /// <remarks>
    /// The order matters and is deliberate. Serilog handles the normal case; the direct file append is
    /// there because the Serilog pipeline itself may be the thing that failed, or may not be
    /// initialized yet, and losing the only record of a crash to a logging failure is the worst
    /// outcome available. Nothing here is allowed to throw: a handler that throws while handling a
    /// crash turns a diagnosable failure into a silent one.
    /// </remarks>
    private static void ReportUnhandledException(string source, Exception? ex, bool fatal)
    {
        if (ex is null)
            return;

        // Break at the throw site when a debugger is attached, so debugging behavior is unchanged by
        // registering these handlers in Debug builds.
        if (Debugger.IsAttached)
            Debugger.Break();

        Debug.WriteLine($"[UNHANDLED:{source}] {ex}");

        try
        {
            // Only tear the pipeline down on truly fatal paths. ThreadException and unobserved
            // task exceptions leave the process running; closing the logger there would silently
            // drop every subsequent log write for the rest of the session.
            if (fatal)
            {
                Log.Fatal(ex, "Unhandled exception ({Source})", source);
                Log.CloseAndFlush();
            }
            else
            {
                Log.Error(ex, "Unhandled exception ({Source})", source);
            }
        }
        catch
        {
            // The logging pipeline is unavailable; the file append below is the remaining channel.
        }

        AppendCrashReport(source, ex);

        try
        {
            MessageBox.Show(
                $"An unhandled exception occurred ({source}):\n\n{ex.GetType().FullName}: {ex.Message}\n\n" +
                $"A report was written to:\n{CrashLogPath}\n\nStack trace:\n{ex.StackTrace}",
                "Unhandled Exception",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        catch
        {
            // Last-resort: never let the handler itself crash the process.
        }
    }

    /// <summary>Path of the direct crash log, alongside the application's other logs.</summary>
    private static string CrashLogPath =>
        Path.Combine(_crashLogDirectory, "unhandled-exceptions.log");

    private static string _crashLogDirectory = AppContext.BaseDirectory;

    /// <summary>
    /// Creates a minimal file-only Serilog logger so failures before the real configuration is loaded
    /// still reach disk.
    /// </summary>
    /// <remarks>
    /// Reads the log directory from settings when it can, falling back to the application directory.
    /// Any failure is ignored: this is a best-effort safety net and must never prevent startup.
    /// Returns the bootstrap settings when they loaded successfully so Main can reuse them.
    /// </remarks>
    private static AppSettings? InitializeCrashLogger()
    {
        AppSettings? bootstrap = null;
        try
        {
            bootstrap = AppSettings.Load();
            if (!string.IsNullOrWhiteSpace(bootstrap.Logging.LogDirectory))
                _crashLogDirectory = bootstrap.Logging.LogDirectory;
        }
        catch
        {
            // Settings unreadable; the application directory is the fallback.
        }

        try
        {
            Directory.CreateDirectory(_crashLogDirectory);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    Path.Combine(_crashLogDirectory, "startup-.log"),
                    rollingInterval: RollingInterval.Day,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }
        catch
        {
            // No logger; ReportUnhandledException still writes the report file directly.
        }

        return bootstrap;
    }

    /// <summary>
    /// Appends a crash report straight to a file, independent of the logging pipeline.
    /// </summary>
    /// <remarks>
    /// A plain text append that uses no configuration and no third-party code path, because the point
    /// is to survive whatever just went wrong. This is the channel that works even when the Serilog
    /// pipeline is the thing that failed, and even when the process is being torn down.
    /// </remarks>
    private static void AppendCrashReport(string source, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(_crashLogDirectory);

            string report =
                $"{new string('=', 80)}{Environment.NewLine}" +
                $"Timestamp : {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}{Environment.NewLine}" +
                $"Source    : {source}{Environment.NewLine}" +
                $"Type      : {ex.GetType().FullName}{Environment.NewLine}" +
                $"Message   : {ex.Message}{Environment.NewLine}" +
                $"Stack     :{Environment.NewLine}{ex}{Environment.NewLine}";

            File.AppendAllText(CrashLogPath, report);
        }
        catch
        {
            // Nothing left to try; the user-facing dialog still reports the exception.
        }
    }
}