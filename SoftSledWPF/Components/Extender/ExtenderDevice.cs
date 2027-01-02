// Intel's UPnP .NET Framework Device Stack, Device Module
// Intel Device Builder Build#1.0.2777.24761

using Intel.UPNP;
using SoftSled.Components.Configuration;
using SoftSled.Components.Diagnostics;
using SoftSled.Components.ExtenderCertificate;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using static System.Net.WebRequestMethods;

namespace SoftSled.Components.Extender {
    /// <summary>
    /// Main implementation of the MCX Key Exchange.
    /// </summary>
    class ExtenderDevice {
        private readonly UPnPDevice device;
        private Logger m_logger;
        private X509Certificate2 _HostCertificate;
        private string _HostCertificateString;
        private string _HostID;
        private string _HostConfirmAuthenticator;
        private string _HostValidateAuthenticator;
        private byte[] _DeviceConfirmNonce;
        private byte[] _DeviceValidateNonce;
        private int _TrustState = 1;
        // The first four digits of the setup key. The pairing page makes a new
        // ExtenderDevice each time it opens, so every pairing gets its own.
        private readonly string _OneTimePassword = NewOneTimePassword();
        private string _OneTimePasswordIter;
        private byte _Iterations;
        private byte _Iter;
        private readonly string _DeviceCertificateSubject;
        private readonly string _DeviceCertificatePath;
        private readonly string _DevicePrivateKeyPath;
        private readonly string _DeviceCertificateString;
        private readonly string _DeviceID;
        private readonly string _DeviceUDN;
        private readonly bool _UseManagedSHA1 = false;

        public ExtenderDevice(Logger logger) {

            #region Get Logger ################################################

            // Add Logger
            m_logger = logger ?? throw new ArgumentNullException("logger");

            #endregion ########################################################


            #region Prepare Certificate #######################################

            string certificatePath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) + "\\Certificates";
            string certificateBaseName = "softsled_extender";

            string CACertPath = Path.Combine(certificatePath + "\\CA\\", "softsled_ca.pem");
            string CAKeyPath = Path.Combine(certificatePath + "\\CA\\", "softsled_ca.key");

            // Host Setup removes older SoftSled CAs, so Media Center no longer accepts a
            // certificate that one of those signed. Replace it, but only when not paired:
            // the new one has another UUID, which would end a pairing that still works.
            string existingCertificate = certificatePath + $"\\{certificateBaseName}.cer";
            bool haveCertificate = System.IO.File.Exists(existingCertificate);
            if (haveCertificate && !SoftSledConfigManager.ReadConfig().IsPaired
                && !ExtenderCertGenerator.IsIssuedBy(existingCertificate, CACertPath)) {
                m_logger.LogInfo("[ExtenderDevice] The Extender Certificate is from an older SoftSled CA, replacing it");
                haveCertificate = false;
            }

            // If there is no Client Certificate
            if (!haveCertificate) {

                _DeviceCertificateSubject = $"SoftSled Extender({Environment.MachineName})";

                // Generate a Client Certificate
                var ca = ExtenderCertGenerator.LoadCaFromPem(CACertPath, CAKeyPath);
                var generated = ExtenderCertGenerator.Generate(ca.Certificate, ca.PrivateKey, _DeviceCertificateSubject);

                // Create Output Path if not Exists
                if (!Directory.Exists(certificatePath)) {
                    Directory.CreateDirectory(certificatePath);
                }
                // Save Output Certificates
                generated.SaveTo(certificatePath, certificateBaseName);
                m_logger.LogInfo($"[ExtenderDevice] Successfully Generated Extender Certificate under {certificatePath}\\{certificateBaseName}.cer");
            } else {
                m_logger.LogInfo($"[ExtenderDevice] Successfully Found Extender Certificate under {certificatePath}\\{certificateBaseName}.cer");
            }

            _DeviceCertificatePath = certificatePath + $"\\{certificateBaseName}.cer";
            _DevicePrivateKeyPath = certificatePath + $"\\{certificateBaseName}_PrivateKey.xml";

            #endregion ########################################################


            #region Get Certificate Device ID #################################

            X509Certificate2 deviceCert = new X509Certificate2(_DeviceCertificatePath);
            string certDeviceId = null;
            foreach (X509Extension certExtension in deviceCert.Extensions) {
                if (certExtension.Oid.Value == "2.5.29.17") {
                    certDeviceId = Encoding.ASCII.GetString(certExtension.RawData).Remove(0, 9);
                    m_logger.LogInfo("[ExtenderDevice] UUID from Extender Certificate: " + certDeviceId);
                    break;
                }
            }

            #endregion ########################################################


            #region Create Certificate String #################################

            // Convert the device certificate to Base64 string
            byte[] deviceCertBytes = deviceCert.RawData;
            byte[] newDeviceCertBytes = new byte[deviceCertBytes.Length + 6];
            newDeviceCertBytes[0] = 0x0;
            newDeviceCertBytes[1] = 0x0;
            newDeviceCertBytes[2] = 0x1;
            newDeviceCertBytes[3] = 0x0;
            newDeviceCertBytes[4] = BitConverter.GetBytes(deviceCertBytes.Length)[1];
            newDeviceCertBytes[5] = BitConverter.GetBytes(deviceCertBytes.Length)[0];
            deviceCertBytes.CopyTo(newDeviceCertBytes, 6);
            _DeviceCertificateString = Convert.ToBase64String(newDeviceCertBytes);

            #endregion ########################################################


            #region Create Embedded Device ####################################

            UPnPDevice embeddedDevice = UPnPDevice.CreateEmbeddedDevice(1, certDeviceId);
            embeddedDevice.FriendlyName = $"SoftSled Media Center Extender ({Environment.MachineName})";
            embeddedDevice.Manufacturer = "SoftSled Project";
            embeddedDevice.ManufacturerURL = "https://github.com/L2N6H5B3/SoftSled2";
            embeddedDevice.ModelName = "SoftSled";
            embeddedDevice.ModelDescription = $"SoftSled Media Center Extender ({Environment.MachineName})";
            embeddedDevice.ModelNumber = "";
            embeddedDevice.HasPresentation = false;
            embeddedDevice.DeviceURN = "urn:schemas-microsoft-com:device:MediaCenterExtender:1";
            embeddedDevice.AddCustomFieldInDescription("X_compatibleId", "MICROSOFT_MCX_0001", "http://schemas.microsoft.com/windows/pnpx/2005/11");
            embeddedDevice.AddCustomFieldInDescription("X_deviceCategory", "MediaDevices", "http://schemas.microsoft.com/windows/pnpx/2005/11");
            embeddedDevice.AddCustomFieldInDescription("pakVersion", "dv2.0.0", "http://schemas.microsoft.com/windows/mcx/2007/06");
            embeddedDevice.AddCustomFieldInDescription("supportedHostVersions", "pc2.0.0", "http://schemas.microsoft.com/windows/mcx/2007/06");
            embeddedDevice.ContentHandler = new ContentHandler(m_logger);

            #region Add MSTA Service ##########################################

            TrustAgreementService TrustAgreementService = new TrustAgreementService(m_logger) {
                TrustState = 4,
                A_ARG_TYPE_Iteration = Convert.ToByte(5)
            };
            TrustAgreementService.External_Exchange = new TrustAgreementService.Delegate_Exchange(TrustAgreementService_Exchange);
            TrustAgreementService.External_Commit = new TrustAgreementService.Delegate_Commit(TrustAgreementService_Commit);
            TrustAgreementService.External_Validate = new TrustAgreementService.Delegate_Validate(TrustAgreementService_Validate);
            TrustAgreementService.External_Confirm = new TrustAgreementService.Delegate_Confirm(TrustAgreementService_Confirm);
            embeddedDevice.AddService(TrustAgreementService);

            #endregion ########################################################


            #region Add MSRX Service ##########################################

            RemotedExperienceService RemotedExperienceService = new RemotedExperienceService(m_logger);
            RemotedExperienceService.External_AcquireNonce = new RemotedExperienceService.Delegate_AcquireNonce(RemotedExperienceService_AcquireNonce);
            RemotedExperienceService.External_Advertise = new RemotedExperienceService.Delegate_Advertise(RemotedExperienceService_Advertise);
            RemotedExperienceService.External_Inhibit = new RemotedExperienceService.Delegate_Inhibit(RemotedExperienceService_Inhibit);
            embeddedDevice.AddService(RemotedExperienceService);

            #endregion ########################################################

            #endregion ########################################################


            #region Create Root Device ########################################

            device = UPnPDevice.CreateRootDevice(1800, 1.0, "\\XD");
            // The root device needs a different UUID from the embedded one. Windows 10/11 names
            // each device after its UUID, ignoring case, and drops the device if both match.
            device.UniqueDeviceName = GetRootDeviceId(certDeviceId); // Unique Device Name causes failure unless lowercase
            //device.UniqueDeviceName = "68c4b624-e1a0-42c5-94b8-4f5fa6fec622"; // W7P01
            //device.UniqueDeviceName = "b8501007-688e-4939-b4a2-fd7c649cdaac";
            //device.UniqueDeviceName = "20000000-0000-0000-0200-0022483E33F6".ToLower();
            //device.UniqueDeviceName = "1B19160E-0B19-433B-9315-40AD98C6F5E0".ToLower();
            device.FriendlyName = $"SoftSled Media Center Extender ({Environment.MachineName})";
            device.Manufacturer = "SoftSled Project";
            device.ManufacturerURL = "https://github.com/L2N6H5B3/SoftSled2";
            device.ModelName = "SoftSled";
            device.ModelDescription = $"SoftSled Media Center Extender ({Environment.MachineName})";
            device.ModelNumber = "";
            device.ModelURL = new Uri("https://github.com/L2N6H5B3/SoftSled2");
            device.HasPresentation = false;
            device.DeviceURN = "urn:schemas-microsoft-com:device:MediaCenterExtenderMFD:1";
            device.AddCustomFieldInDescription("X_deviceCategory", "MediaDevices", "http://schemas.microsoft.com/windows/pnpx/2005/11");
            device.ProductCode = "";
            device.SerialNumber = "";
            device.ContentHandler = new ContentHandler(m_logger);
            device.AddService(new NullService());

            // Add Embedded Device to Root Device
            device.AddDevice(embeddedDevice);

            #endregion ########################################################


            //Get the device id to use in the communication...
            _DeviceID = "uuid:" + embeddedDevice.UniqueDeviceName;
            _DeviceUDN = "uuid:" + device.UniqueDeviceName;

            // Setting the initial value of evented variables
            m_logger.LogInfo($"[ExtenderDevice] Successfully Configured Extender with UDN '{_DeviceUDN}'");

        }

        public void Start() {
            device.StartDevice(3391);

            m_logger.LogInfo("[ExtenderDevice] Started Device Broadcasting");
        }

        public void Stop() {
            device.StopDevice();

            m_logger.LogInfo("[ExtenderDevice] Stopped Device Broadcasting");
        }

        #region SOAP RXAD Procedures ##########################################

        private byte[] _RES_DeviceNonce = null;
        private byte[] _RES_HostNonce = null;
        private string _RES_ApplicationId = null;
        private string _RES_ApplicationVersion = null;
        private string _RES_ExperienceEndpointUri = null;
        private string _RES_ExperienceEndpointData = null;
        private string _RES_SignatureAlgorithm = null;
        private string _RES_Signature = null;
        private string _RES_HostCertificate = null;

        public void RemotedExperienceService_AcquireNonce(string HostId, out uint Nonce, out string SupportedSignatureAlgorithms, out bool AttachCertificate) {
            _RES_DeviceNonce = GenerateNonce();
            Nonce = BitConverter.ToUInt32(_RES_DeviceNonce, 0);
            SupportedSignatureAlgorithms = "rSASSA-PSS-Default-Identifier";
            AttachCertificate = false;

            m_logger.LogInfo("[RXAD] RemotedExperienceService_AcquireNonce(" + HostId.ToString() + ")");
        }

        public void RemotedExperienceService_Advertise(uint Nonce, string HostId, string ApplicationId, string ApplicationVersion, string ApplicationData, string HostFriendlyName, string ExperienceFriendlyName, string ExperienceIconUri, string ExperienceEndpointUri, string ExperienceEndpointData, string SignatureAlgorithm, string Signature, string HostCertificate) {
            _RES_HostNonce = BitConverter.GetBytes(Nonce);
            _RES_ApplicationId = ApplicationId;
            _RES_ApplicationVersion = ApplicationVersion;
            _RES_ExperienceEndpointUri = ExperienceEndpointUri;
            _RES_ExperienceEndpointData = ExperienceEndpointData;
            _RES_SignatureAlgorithm = SignatureAlgorithm;
            _RES_Signature = Signature;
            _RES_HostCertificate = HostCertificate;
            m_logger.LogInfo("[RXAD] RemotedExperienceService_Advertise(" + Nonce.ToString() + HostId.ToString() + ApplicationId.ToString() + ApplicationVersion.ToString() + ApplicationData.ToString() + HostFriendlyName.ToString() + ExperienceFriendlyName.ToString() + ExperienceIconUri.ToString() + ExperienceEndpointUri.ToString() + ExperienceEndpointData.ToString() + SignatureAlgorithm.ToString() + Signature.ToString() + HostCertificate.ToString() + ")");

            // parse endpoint data 
            Dictionary<String, String> endpointData = new Dictionary<string, string>();
            foreach (string part in ExperienceEndpointData.Split(';')) {
                string[] nameValuePair = part.Split(new char[] { '=' }, 2);
                endpointData.Add(nameValuePair[0], nameValuePair[1]);
            }

            // decrypt MCX user password with cert's signing key (private key)
            RSACryptoServiceProvider rsa = new RSACryptoServiceProvider();
            rsa.FromXmlString(System.IO.File.ReadAllText(_DevicePrivateKeyPath));

            byte[] cryptedPass = Convert.FromBase64String(endpointData["encryptedpassword"]);
            string rdpPass = "";
            try {
                rdpPass = Encoding.ASCII.GetString(rsa.Decrypt(cryptedPass, true));
            } catch (Exception ex) {
                m_logger.LogInfo("[RXAD] RSA decryption of encrypted password failed " + ex.Message);
                m_logger.LogInfo("[RXAD] Extender Experience Pairing has failed!");
            }

            string rdpHost = ExperienceEndpointUri.Substring(6, ExperienceEndpointUri.Length - 12);
            string rdpUser = endpointData["user"];

            m_logger.LogInfo("[RXAD] RDP Host: " + rdpHost);
            m_logger.LogInfo("[RXAD] RDP User: " + rdpUser);
            //m_logger.LogInfo("[RXAD] RDP clear text Password: " + rdpPass);

            SoftSledConfig config = SoftSledConfigManager.ReadConfig();
            config.IsPaired = true;
            config.DeviceUDN = _DeviceUDN;
            config.RdpLoginHost = rdpHost;
            config.RdpLoginUserName = rdpUser;
            config.RdpLoginPassword = rdpPass;
            // HostFriendlyName isn't the computer's name (Windows 7 sends "Windows 7").
            config.HostName = SoftSledConfig.HostNameFromUser(rdpUser);
            config.HostMacAddress = SoftSledConfig.MacFromApplicationData(ApplicationData);
            m_logger.LogInfo("[RXAD] Host name: " + (config.HostName.Length > 0 ? config.HostName : "unknown")
                + ", MAC address: " + (config.HostMacAddress.Length > 0 ? config.HostMacAddress : "not sent"));
            SoftSledConfigManager.WriteConfig(config);

            m_logger.LogInfo("[RXAD] Extender Experience data exchanged!");
        }

        public void RemotedExperienceService_Inhibit(uint Nonce, string HostId, string ApplicationId, string ApplicationVersion, string ApplicationData, uint ReasonCode, string ReasonMessage, string SignatureAlgorithm, string Signature, string HostCertificate) {
            m_logger.LogDebug("[RXAD] RemotedExperienceService_Inhibit(" + Nonce.ToString() + HostId.ToString() + ApplicationId.ToString() + ApplicationVersion.ToString() + ApplicationData.ToString() + ReasonCode.ToString() + ReasonMessage.ToString() + SignatureAlgorithm.ToString() + Signature.ToString() + HostCertificate.ToString() + ")");
        }

        #endregion ############################################################


        #region SOAP MSTA Procedures ##########################################

        public void TrustAgreementService_Exchange(string HostID, string HostCertificate, byte IterationsRequired, string HostConfirmAuthenticator, out string DeviceID, out string DeviceCertificate, out string DeviceConfirmAuthenticator) {
            // 1. Check
            //   A. The <HostID>, <HostCertificate>, <IterationsRequired>, and <HostConfirmAuthenticator> elements MUST be syntactically validated.
            //   B. The <HostCertificate> (_HostCertificate) MAY be validated as per any vendor-defined rules.
            //   C. The <IterationsRequired> (N) MAY additionally be checked per vendor-defined rules.
            if (_TrustState != 1) {
                /* TODO: send soap error message, invalid */
                m_logger.LogInfo("[MSTA] Exchanging - TrustState Invalid");
            }

            // 2. Save Parameters
            //   _HostID, _HostCertificate, and _HostConfirmAuthenticator
            _HostID = HostID;
            _HostCertificate = Utility.Utility.ConvertBase64StringToCert(HostCertificate); // Just because
            _HostCertificateString = HostCertificate;
            _HostConfirmAuthenticator = HostConfirmAuthenticator;
            _Iterations = IterationsRequired;
            _Iter = 1;

            // 3. Generate and locally save _DeviceConfirmNonce.
            _DeviceConfirmNonce = GenerateNonce();

            // 4. Set TrustState from 1 (Exchanging) to 2 (Committing).
            _TrustState = 2;

            // 5. Start one-minute timeout timer
            // todo: time out check

            // 6. Send values back to host
            //    DeviceID - the UUID of the enclosing UPnP device, as specified in A_ARG_Type_EndpointID 
            //    DeviceCertificate - as specified in A_ARG_TYPE_Certificate 
            //    DeviceConfirmAuthenticator - an HMAC as specified in section 3.1.1, calculated as:
            //                                 Base64 (HMAC(_DeviceConfirmNonce, UTF-8 (N + OTP + _DeviceID + _DeviceCertificate) ).
            DeviceID = _DeviceID;
            DeviceCertificate = _DeviceCertificateString;
            DeviceConfirmAuthenticator = GenerateDeviceMsgAuthCode(_DeviceConfirmNonce, _Iterations, _OneTimePassword);

            //System.Threading.Thread.Sleep(5000);
            //m_logger.LogInfo("[MSTA] TrustAgreementService_Exchange(HostID : \"" + HostID.ToString() + "\",HostCertificate : \"" + HostCertificate.ToString() + "\",IterationsRequired : " + IterationsRequired.ToString() + ",HostConfirmAuthenticator : \"" + HostConfirmAuthenticator.ToString() + "\")");
            m_logger.LogInfo("[MSTA] Exchange Complete");
        }

        public void TrustAgreementService_Commit(string HostID, byte Iteration, string HostValidateAuthenticator, out string DeviceValidateAuthenticator) {

            m_logger.LogInfo($"Iteration: {Convert.ToInt32(_Iter)}");
            // 1. Check
            //    A. The <HostID>, <Iteration>, and <HostValidateAuthenticator> (_HostValidateAuthenticatorIter) elements MUST be syntactically validated.
            //    B. The <HostID> MUST match the value of the _HostID obtained in the Exchange action.
            if (_TrustState != 2) {
                /* TODO: send soap error message, invald */
                m_logger.LogInfo("[MSTA] Committing - TrustState Invalid");
            }
            if (HostID != _HostID) {
                /* TODO: send soap error message, invald */
                m_logger.LogInfo("[MSTA] Invalid HostID");
            }
            if (Iteration != _Iter) {
                /* TODO: send soap error message, invalid */
                m_logger.LogInfo("[MSTA] Invalid Iteration");
            }

            // 2. Save the HostValidateAuthenticator for Validation step
            _HostValidateAuthenticator = HostValidateAuthenticator;

            // 3. Set TrustState from 2 (Committing) to 3 (Validating).
            _TrustState = 3;

            // 4. Generate _DeviceValidateNonceIter
            _DeviceValidateNonce = GenerateNonce();

            // 5. Send values back to host
            //    DeviceValidateAuthenticator - an HMAC as specified in section 3.1.1, calculated as:
            //                                  Base64( HMAC( _DeviceValidateNonceIter, UTF-8( Iter + OTPIter + _DeviceID + _DeviceCertificate ) ).
            DeviceValidateAuthenticator = GenerateDeviceMsgAuthCode(_DeviceValidateNonce, _Iter, GetOTPIter());

            //System.Threading.Thread.Sleep(5000);
            //m_logger.LogInfo("[MSTA] TrustAgreementService_Commit(HostID : \"" + HostID.ToString() + "\",Iteration : \"" + Iteration.ToString() + "\",HostValidateAuthenticator : " + HostValidateAuthenticator.ToString() + ")");
            m_logger.LogInfo("[MSTA] Commit Complete");
        }

        public void TrustAgreementService_Validate(string HostID, byte Iteration, string HostValidateNonce, out string DeviceValidateNonce) {
            // 1. Check
            //    A. The <HostID>, <Iteration>, and <HostValidateNonce> (_HostValidateNonceIter) elements MUST be syntactically validated.
            //    B. The <HostID> MUST match the value of the _HostID obtained in the Exchange action.
            //    C. The <Iteration> number MUST be equal to the device's current iteration number, Iter.
            //    D. The value of HMAC(_HostValidateNonceIter, UTF-8(Iter + OTPIter + _HostID + _HostCertificate) ) calculated as specified in section 3.1.1, MUST match the _HostValidateAuthenticatorIter obtained in the Commit action.
            if (_TrustState != 3) {
                /* TODO: send soap error message, invald */
                m_logger.LogInfo("[MSTA] Validating - TrustState Invalid");
            }
            if (HostID != _HostID) {
                /* TODO: send soap error message, invald */
                m_logger.LogInfo("[MSTA] Validating - HostID Invalid");
            }
            if (Iteration != _Iter) {
                /* TODO: send soap error message, invalid */
                m_logger.LogInfo("[MSTA] Validating - Iteration Invalid");
            }

            string generatedHostValidateAuthenticator = GenerateHostMsgAuthCode(Convert.FromBase64String(HostValidateNonce), _Iter, GetOTPIter());

            if (_HostValidateAuthenticator != generatedHostValidateAuthenticator) {
                /* TODO: send soap error message, invalid */
                m_logger.LogInfo("Failed to validate host trust agreement, '" + _HostValidateAuthenticator + "' does not match '" + generatedHostValidateAuthenticator + "'");
                // Note, if we can't validate this how is host going to validate device?

            }

            // 3. Set TrustState from 3 (Validating) to 4 (Confirming), if this is the last iteration, or to 2 (Committing) if this is not the last iteration.
            if (_Iter == _Iterations) {
                m_logger.LogInfo("[MSTA] Last Iteration");
                /* Last iteration */
                _TrustState = 4;
            } else {
                _TrustState = 2;
            }

            // 2. Increment Iteration
            _Iter = Convert.ToByte(Convert.ToInt32(_Iter) + 1);

            // 4. Send values back to host
            //    DeviceValidateNonce - a Base64 encoded string of _DeviceValidateNonceIter, which is the 20-octet random number acquired in TrustAS_Commit.
            DeviceValidateNonce = Convert.ToBase64String(_DeviceValidateNonce);

            //System.Threading.Thread.Sleep(5000);
            //m_logger.LogInfo("[MSTA] TrustAgreementService_Validate(HostID : \"" + HostID.ToString() + "\",Iteration : \"" + Iteration.ToString() + "\",HostValidateNonce : \"" + HostValidateNonce.ToString() + "\",\"DeviceValidateNonce : \"" + DeviceValidateNonce + "\")");
            m_logger.LogInfo("[MSTA] Validate Complete");
        }

        public void TrustAgreementService_Confirm(string HostID, byte IterationsRequired, string HostConfirmNonce, out string DeviceConfirmNonce) {
            // 1. Check
            //    A. The <HostID>, <HostConfirmNonce>, and <IterationsRequired> (N) MUST be syntactically validated.
            //    B. The <HostID> MUST match the value of the _HostID obtained in the Exchange action.
            //    C. The value of HMAC(_HostConfirmNonce, UTF-8 (N + OTP + _HostID + _HostCertificate) ), as specified in section 3.1.1, MUST match the _HostConfirmAuthenticator acquired in the Exchange action.
            // TODO: 

            // 2. Store the following values in a tamper-proof persistent store.
            //    _HostID and _HostCertificate 
            // TODO:

            _TrustState = 0;

            // 3. Send values back to host
            //    <DeviceConfirmNonce>, a Base64 encoded string of _DeviceConfirmNonce, which is the 20 octet random number acquired in section TrustAS_Exchange.
            DeviceConfirmNonce = Convert.ToBase64String(_DeviceConfirmNonce);

            //m_logger.LogInfo("TrustAgreementService_Confirm(" + HostID.ToString() + IterationsRequired.ToString() + HostConfirmNonce.ToString() + ")");
            m_logger.LogInfo("[MSTA] Extender successfully exchanged certificates!");
        }

        private byte[] GenerateNonce() {
            //Generate the nonce 20-octet (160 bits)
            byte[] nonce = new byte[20];
            Random randNum = new Random();
            randNum.NextBytes(nonce);
            return nonce;
        }

        private string GenerateDeviceMsgAuthCode(byte[] key_Nonce, byte N_or_Iter, string OTP_or_OTPIter) {
            byte[] text_Utf8Concat = Encoding.UTF8.GetBytes(N_or_Iter + OTP_or_OTPIter + _DeviceID + _DeviceCertificateString);
            string reverseText = Encoding.UTF8.GetString(text_Utf8Concat);

            HMACSHA1 sha1Hashing = new HMACSHA1(key_Nonce, _UseManagedSHA1);
            byte[] hashedBytes = sha1Hashing.ComputeHash(text_Utf8Concat);

            return Convert.ToBase64String(hashedBytes);
        }

        private string GenerateHostMsgAuthCode(byte[] key_Nonce, byte N_or_Iter, string OTP_or_OTPIter) {
            byte[] text_Utf8Concat = Encoding.UTF8.GetBytes(N_or_Iter + OTP_or_OTPIter + _HostID + _HostCertificateString);
            string reverseText = Encoding.UTF8.GetString(text_Utf8Concat);

            HMACSHA1 sha1Hashing = new HMACSHA1(key_Nonce, _UseManagedSHA1);
            byte[] hashedBytes = sha1Hashing.ComputeHash(text_Utf8Concat);

            return Convert.ToBase64String(hashedBytes);
        }

        private string GetOTPIter() {
            int iterationNum = Convert.ToInt32(_Iter);
            //generate the OTP iteration string.  basically a partial of the whole string that is (string / total_iterations) in length and iteration into it.
            int lastNIter = _OneTimePassword.Length % _Iterations;
            int size = (iterationNum > (_Iterations - lastNIter)) ? Convert.ToInt32(_OneTimePassword.Length / _Iterations) + 1 : Convert.ToInt32(_OneTimePassword.Length / _Iterations);
            int start = (Convert.ToInt32(_OneTimePassword.Length / _Iterations)) * (iterationNum - 1);
            m_logger.LogInfo("OTP_Iter for Iteration " + iterationNum + " is " + size + " digit(s) long");
            return _OneTimePassword.Substring(start, size);
        }

        #endregion #############################################################


        #region Utilities ######################################################

        private static string NewOneTimePassword() {
            var digits = new StringBuilder(4);
            var value = new byte[1];
            using (var random = RandomNumberGenerator.Create()) {
                while (digits.Length < 4) {
                    random.GetBytes(value);
                    // Skip 250-255, which would make 0 to 5 come up more often.
                    if (value[0] < 250) digits.Append((char)('0' + value[0] % 10));
                }
            }
            return digits.ToString();
        }

        // Derives a stable, lowercase UUID for the root device from the certificate's UUID.
        private static string GetRootDeviceId(string certDeviceId) {
            using (var md5 = System.Security.Cryptography.MD5.Create()) {
                byte[] hash = md5.ComputeHash(Encoding.ASCII.GetBytes("SoftSled root device " + certDeviceId.ToLowerInvariant()));
                return new Guid(hash).ToString();
            }
        }

        public string GetPairingCode() {
            if (_OneTimePassword.Length != 4)
                throw new ArgumentException("OTP must be exactly 4 digits.", nameof(_OneTimePassword));

            // 1. Format as the UPnP UDN expected by the hash function
            string udn = _DeviceUDN;

            // 2. Microsoft's custom 32-bit string hashing algorithm
            uint num = 0U;
            for (int i = 0; i < udn.Length; i++) {
                num = (uint)udn[i] + (num * 8192U) + (num >> 19);
            }

            // 3. Derive the 3-digit Affiliation Code
            uint affiliationCode = num - (num / 997U) * 997U + 2U;

            // 4. Construct the 7-digit base (OTP + zero-padded Affiliation Code)
            string pinBase = $"{_OneTimePassword}{affiliationCode:D3}";

            // 5. Calculate the WPS Modulo-10 Checksum
            int accum = 0;
            int[] weights = { 3, 1, 3, 1, 3, 1, 3 };

            for (int i = 0; i < 7; i++) {
                // Convert the char back to an integer
                accum += weights[i] * (pinBase[i] - '0');
            }

            int checkDigit = (10 - (accum % 10)) % 10;

            // 6. Return the final formatted PIN string
            return $"{pinBase.Substring(0, 4)}-{pinBase.Substring(4, 3)}{checkDigit}";
        }

        #endregion #############################################################
    }
}