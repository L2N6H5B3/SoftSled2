using System;
using System.IO;
using System.Reflection;
using System.Xml.Serialization;

namespace SoftSled.Components.Configuration {

    class SoftSledConfigManager {
        static string XML_Path = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) + "\\Config.xml";
        static readonly object _gate = new object();     // read and written from several threads

        public static SoftSledConfig ReadConfig() { lock (_gate) return ReadConfigCore(); }

        private static SoftSledConfig ReadConfigCore() {
            SoftSledConfig config;

            if (!File.Exists(XML_Path)) {
                // Config file does not exist, create a default one.

                config = new SoftSledConfig();
                WriteConfigCore(config);

            }

            using (TextReader textReader = new StreamReader(XML_Path)) {
                XmlSerializer xmlSerializer = new XmlSerializer(typeof(SoftSledConfig));
                config = (SoftSledConfig)xmlSerializer.Deserialize(textReader);
            }

            // Carry a pre-merge Config.xml's log/dump folders over to the single
            // DiagnosticsDirectory root so an upgrade keeps writing where the
            // user pointed it. In-memory only — see MigrateLegacyPaths.
            config.MigrateLegacyPaths();

            return config;
        }

        public static void WriteConfig(SoftSledConfig config) { lock (_gate) WriteConfigCore(config); }

        private static void WriteConfigCore(SoftSledConfig config) {
            if (config == null)
                throw new ArgumentNullException("config");

            using (TextWriter textWriter = new StreamWriter(XML_Path, false)) {
                XmlSerializer xmlSerializer = new XmlSerializer(typeof(SoftSledConfig));
                xmlSerializer.Serialize(textWriter, config);
            }
        }

    }
}
