using System;
using System.ServiceProcess;

namespace SoftSled.TermsrvPatch {

    /// <summary>
    /// Stop/start helpers for Remote Desktop Services (<c>TermService</c>) and
    /// its dependent <c>UmRdpService</c>. Stopping TermService unloads
    /// termsrv.dll from its <c>svchost</c>, which frees the on-disk file so the
    /// patched copy can be written and then loaded on the next start.
    /// </summary>
    internal static class ServiceControl {

        private const string TermService   = "TermService";
        private const string UmRdpService  = "UmRdpService";

        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

        public static bool Exists(string name) {
            foreach (var sc in ServiceController.GetServices())
                if (string.Equals(sc.ServiceName, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public static ServiceControllerStatus? StatusOf(string name) {
            try { using (var sc = new ServiceController(name)) return sc.Status; }
            catch { return null; }
        }

        /// <summary>
        /// Try to stop TermService (and UmRdpService first). Returns true if
        /// TermService ended up Stopped. Does NOT throw — a false return means
        /// "couldn't stop it, fall back to a reboot-based replace".
        /// </summary>
        public static bool TryStopTermService(Action<string> log) {
            TryStop(UmRdpService, log); // dependent; ignore if absent/failed
            return TryStop(TermService, log);
        }

        /// <summary>Start TermService (best effort). Returns true if Running.</summary>
        public static bool TryStartTermService(Action<string> log) {
            return TryStart(TermService, log);
        }

        private static bool TryStop(string name, Action<string> log) {
            if (!Exists(name)) return true;
            try {
                using (var sc = new ServiceController(name)) {
                    if (sc.Status == ServiceControllerStatus.Stopped) {
                        log("    " + name + " already stopped.");
                        return true;
                    }
                    if (sc.CanStop) {
                        log("    Stopping " + name + " ...");
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
                    }
                    sc.Refresh();
                    bool stopped = sc.Status == ServiceControllerStatus.Stopped;
                    log("    " + name + " is now " + sc.Status + ".");
                    return stopped;
                }
            } catch (Exception ex) {
                log("    Could not stop " + name + ": " + ex.Message);
                return false;
            }
        }

        private static bool TryStart(string name, Action<string> log) {
            if (!Exists(name)) { log("    " + name + " not found."); return false; }
            try {
                using (var sc = new ServiceController(name)) {
                    if (sc.Status == ServiceControllerStatus.Running) {
                        log("    " + name + " already running.");
                        return true;
                    }
                    log("    Starting " + name + " ...");
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, Wait);
                    sc.Refresh();
                    log("    " + name + " is now " + sc.Status + ".");
                    return sc.Status == ServiceControllerStatus.Running;
                }
            } catch (Exception ex) {
                log("    Could not start " + name + ": " + ex.Message);
                return false;
            }
        }
    }
}
