using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;
using Crestron.SimplSharp.Net.Https;
using Crestron.SimplSharpPro.DeviceSupport;
using Newtonsoft.Json;
using PepperDash.Core;
using PepperDash.Core.Logging;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Bridges;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.Devices;
using RequestType = Crestron.SimplSharp.Net.Https.RequestType;

namespace PepperDash.Essentials.PanoptoCloud
{
    public class PanoptoCloudController : ReconfigurableBridgableDevice, ICommunicationMonitor
    {
        private readonly string _url;
        private readonly string _username;
        private readonly string _password;
        private readonly CTimer _oauthTimer;
        private readonly CTimer _pollTimer;
        private readonly CTimer _recordingTimer;

        private readonly PanoptoCloudStatusMonitor _monitor;

        private string _token;
        private RecoderInfo _recorder = new RecoderInfo();

        private int _defaultLength = 90;
        private Guid _currentRecordingId;
        private string _currentRecordingName;
        private DateTime _currentRecordingStartTime;
        private DateTime _currentRecordingEndTime;

        public readonly IntFeedback RecorderStatusInt;
        public readonly StringFeedback RecorderStatusString;

        public readonly BoolFeedback IsRecording;
        public readonly BoolFeedback IsPaused;
        public readonly BoolFeedback IsOnline;
        public readonly StringFeedback NameFeedback;
        public readonly StringFeedback CurrentRecordingId;
        public readonly StringFeedback CurrentRecordingName;
        public readonly StringFeedback CurrentRecordingStartTime;
        public readonly StringFeedback CurrentRecordingEndTime;
        public readonly StringFeedback CurrentRecordingLength;
        public readonly StringFeedback CurrentRecordingMinutesRemaining;
        public readonly IntFeedback DefaultLength;
        public readonly BoolFeedback NextRecordingExists;
        public readonly HttpsClient Client;

        // The recorder poll, the recording poll and bridge commands all run on different
        // threads, but share one HttpsClient, which handles one request at a time: a second
        // Dispatch while one is in flight returns null. Send() makes them take turns.
        private readonly object _clientLock = new object();

        // Set while a poll is running, so a slow reply does not stack polls up behind the lock.
        private int _pollingRecorder;
        private int _pollingRecording;

        private string _lastTokenProblem;

        static PanoptoCloudController()
        {
            CrestronConsole.AddNewConsoleCommand(
                s =>
                {
                    string clientId;
                    var device = FindForConsole(s, out clientId);
                    if (device == null)
                        return;

                    if (String.IsNullOrEmpty(clientId))
                    {
                        CrestronConsole.ConsoleCommandResponse("Client Id cannot be blank");
                        return;
                    }
                    device.SetClientId(clientId);

                }, "PANOPTOCLIENT", "Format: [Device_Key]:[Client_Id]", ConsoleAccessLevelEnum.AccessAdministrator);

            CrestronConsole.AddNewConsoleCommand(
                s =>
                {
                    string clientSecret;
                    var device = FindForConsole(s, out clientSecret);
                    if (device == null)
                        return;

                    if (String.IsNullOrEmpty(clientSecret))
                    {
                        CrestronConsole.ConsoleCommandResponse("Client Secret cannot be blank");
                        return;
                    }
                    device.SetClientSecret(clientSecret);

                }, "PANOPTOSECRET", "Format: [Device_Key]:[Client_Secret]", ConsoleAccessLevelEnum.AccessAdministrator);
        }

        /// <summary>
        /// Split "key:value" console input and find the device.
        /// </summary>
        /// <remarks>
        /// Splits on the first colon only. A client secret may contain colons, and splitting on all
        /// of them stored whatever came before the second one. A missing value used to throw.
        /// </remarks>
        private static PanoptoCloudController FindForConsole(string input, out string value)
        {
            var parts = (input ?? String.Empty).Split(new[] { ':' }, 2);
            value = parts.Length > 1 ? parts[1].Trim() : String.Empty;

            var key = parts[0].Trim();
            var device =
                DeviceManager.AllDevices.OfType<PanoptoCloudController>().
                    FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

            if (device == null)
                CrestronConsole.ConsoleCommandResponse("Device not found");

            return device;
        }

        public PanoptoCloudController(DeviceConfig config)
            : base(config)
        {
            var props = config.Properties.ToObject<PanoptoCloudControllerProperties>();
            _url = props.Url;
            _username = props.Username;
            _password = props.Password;

            _oauthTimer = new CTimer(o => _token = String.Empty, Timeout.Infinite);

            _pollTimer = new CTimer(o => PollRecorder(), Timeout.Infinite);

            _recordingTimer = new CTimer(o => PollCurrentRecording(), Timeout.Infinite);

            _monitor = new PanoptoCloudStatusMonitor(this, 30000, 60000);

            // Subscribed here, not in Initialize: the bridge sends the recorder name as soon as
            // SIMPL connects, and the search that sets off can come back before Initialize runs.
            _monitor.StatusChange += OnMonitorStatusChange;

            IsRecording = new BoolFeedback(() => _recorder != null && (_recorder.State == RemoteRecorderState.Recording || _recorder.State == RemoteRecorderState.Paused));

            IsPaused = new BoolFeedback(() => _recorder != null && (_recorder.State == RemoteRecorderState.Paused));

            RecorderStatusInt = new IntFeedback(() => _recorder == null ? (int)RemoteRecorderState.Unknown : (int)_recorder.State);

            RecorderStatusString = new StringFeedback(() =>_recorder == null ? RemoteRecorderState.Unknown.ToString() : _recorder.State.ToString());

            CurrentRecordingStartTime = new StringFeedback(() => _currentRecordingId != Guid.Empty ? _currentRecordingStartTime.ToString("G") : String.Empty);

            CurrentRecordingEndTime = new StringFeedback(() => _currentRecordingId != Guid.Empty ? _currentRecordingEndTime.ToString("G") : String.Empty);

            CurrentRecordingName = new StringFeedback(() => _currentRecordingName);

            CurrentRecordingId = new StringFeedback(() => _currentRecordingId != Guid.Empty ? _currentRecordingId.ToString("D") : String.Empty);

            CurrentRecordingLength = new StringFeedback(() => _currentRecordingId.CurrentRecordingLength(_currentRecordingStartTime, _currentRecordingEndTime));

            CurrentRecordingMinutesRemaining = new StringFeedback(() => _currentRecordingId.CurrentRecordingTimeRemaining(_currentRecordingEndTime));

            DefaultLength = new IntFeedback(() => _defaultLength);

            NextRecordingExists = new BoolFeedback(() => false); // TODO [] implement next recording logic

            NameFeedback = new StringFeedback(() => Name);

            IsOnline = new BoolFeedback(() => _monitor.IsOnline);

            Client = new HttpsClient().WithDefaultSettings();

            Client.PeerVerification = false;

            // Every request waits its turn on this client, so one that hangs holds up the rest:
            // give up after 15s rather than the default minute.
            Client.TimeoutEnabled = true;
            Client.Timeout = 15;
        }

        public override bool CustomActivate()
        {
            RecorderStatusInt.OutputChange += (sender, args) =>
            {
                IsRecording.FireUpdate();
                IsPaused.FireUpdate();
                RecorderStatusString.FireUpdate();
            };

            CurrentRecordingEndTime.OutputChange += (sender, args) =>
            {
                CurrentRecordingLength.FireUpdate();
                CurrentRecordingMinutesRemaining.FireUpdate();
            };

            RecorderStatusString.OutputChange +=
                (sender, args) => Debug.Console(1, this, "Recorder Status:{0}", args.StringValue);

            IsRecording.FireUpdate();
            IsPaused.FireUpdate(); ;
            IsOnline.FireUpdate();
            RecorderStatusInt.FireUpdate();
            RecorderStatusString.FireUpdate();
            CurrentRecordingId.FireUpdate();
            CurrentRecordingName.FireUpdate();
            CurrentRecordingStartTime.FireUpdate();
            CurrentRecordingName.FireUpdate();
            DefaultLength.FireUpdate();
            NameFeedback.FireUpdate();

            return base.CustomActivate();
        }

        public void SetClientId(string clientId)
        {
            var key = Key + "-" + "ClientId";
            var storageResult = CrestronSecureStorage.Store(key,
                false,
                Encoding.ASCII.GetBytes(clientId),
                Encoding.ASCII.GetBytes(key));

            if (storageResult != eCrestronSecureStorageStatus.Ok)
            {
                Debug.Console(1, this, "Failed to store clientId");
                return;
            }

            CrestronSecureStorage.Flush();
            Debug.Console(1, this, "Succesfully stored clientId");
        }

        public void SetClientSecret(string clientSecret)
        {
            var key = Key + "-" + "ClientSecret";
            var storageResult = CrestronSecureStorage.Store(key,
                false,
                Encoding.ASCII.GetBytes(clientSecret),
                Encoding.ASCII.GetBytes(key));

            if (storageResult != eCrestronSecureStorageStatus.Ok)
            {
                Debug.Console(1, this, "Failed to store clientSecret");
                return;
            }

            CrestronSecureStorage.Flush();
            Debug.Console(1, this, "Succesfully stored clientSecret");
        }

        public override void Initialize()
        {
            _monitor.Start();

            _pollTimer.Reset(5000, 10000);
        }

        /// <summary>
        /// Say once when Panopto stops or starts answering, and forget the recorder's state once
        /// it has been silent long enough to be called offline.
        /// </summary>
        /// <remarks>
        /// The poll keeps the last good answer through a failed request, so one slow reply does
        /// not flicker the panel to offline. That makes this the place stale state is dropped.
        /// </remarks>
        private void OnMonitorStatusChange(object sender, MonitorStatusChangeEventArgs args)
        {
            IsOnline.FireUpdate();

            switch (args.Status)
            {
                case MonitorStatus.IsOk:
                    this.LogInformation("Panopto is answering");
                    break;
                case MonitorStatus.InWarning:
                    this.LogWarning("Panopto is not answering");
                    break;
                case MonitorStatus.InError:
                    this.LogWarning("Panopto is offline; clearing the recorder's last state");
                    _recorder = new RecoderInfo();
                    RecorderStatusInt.FireUpdate();
                    break;
            }
        }

        public bool CheckTokenAndUpdate()
        {
            return !String.IsNullOrEmpty(_token) || UpdateToken();
        }

        public bool UpdateToken()
        {
            const string path = "/Panopto/oauth2/connect/token";
            var url = _url + path;
            try
            {
                string clientId;
                if (!Utils.TryGetValueFromSecureStorage(Key + "-" + "ClientId", out clientId))
                {
                    ReportTokenProblem("Client Id not set");
                    return false;
                }

                string clientSecret;
                if (!Utils.TryGetValueFromSecureStorage(Key + "-" + "ClientSecret", out clientSecret))
                {
                    ReportTokenProblem("Client Secret not set");
                    return false;
                }

                Debug.Console(1, this, "Getting token...");
                var token = PanoptoOauthClient.GetToken(url, _username, _password, clientId, clientSecret);
                _token = token.AccessToken;

                var expireTime = token.ExpiresIn * 1000 - 500;
                _oauthTimer.Reset(expireTime);

                _lastTokenProblem = null;
                Debug.Console(1, this, "Success!  Token expires at: {0}", DateTime.Now.AddMilliseconds(expireTime).ToShortTimeString());
                return true;
            }
            catch (Exception ex)
            {
                _oauthTimer.Reset();
                ReportTokenProblem("Error getting the token: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Log a token problem as a warning the first time, and quietly while it repeats: the
        /// recorder poll asks for a token every ten seconds.
        /// </summary>
        private void ReportTokenProblem(string problem)
        {
            if (problem == _lastTokenProblem)
            {
                Debug.Console(1, this, "{0}", problem);
                return;
            }

            _lastTokenProblem = problem;
            this.LogWarning("{0}", problem);
        }

        public void SetDeviceName(string name)
        {
            if (String.IsNullOrEmpty(name))
                throw new ArgumentException("name");

            Name = name;
            Config.Name = Name;
            SetConfig(Config);
            NameFeedback.FireUpdate();
            PollRecorder();
        }

        public void IncrementDefaultLength(ushort inc)
        {
            _defaultLength += inc;
            if (_defaultLength < 15)
            {
                _defaultLength = 15;
            }
            DefaultLength.FireUpdate();
        }

        public void DecrementDefaultLength(ushort dec)
        {
            _defaultLength -= dec;
            if (_defaultLength < 15)
            {
                _defaultLength = 15;
            }
            DefaultLength.FireUpdate();
        }

        public void SetDefaultLength(ushort value)
        {

            _defaultLength = value;
            if (_defaultLength < 15)
            {
                _defaultLength = 15;
            }
            DefaultLength.FireUpdate();
        }

        /// <summary>
        /// Read the recorder. True when it is known.
        /// </summary>
        /// <remarks>
        /// This used to return the opposite, which inverted every caller: "if (id is empty and
        /// !PollRecorder()) return;" gave up exactly when the poll had just found the recorder, so
        /// a Stop or Extend sent before the first background poll did nothing at all.
        /// </remarks>
        public bool PollRecorder()
        {
            if (System.Threading.Interlocked.Exchange(ref _pollingRecorder, 1) == 1)
                return !_recorder.Id.Equals(Guid.Empty);

            try
            {
                return ReadRecorder();
            }
            catch (Exception ex)
            {
                Debug.Console(1, this, "Error polling recorder: {0}", ex.Message);
                return !_recorder.Id.Equals(Guid.Empty);
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _pollingRecorder, 0);
            }
        }

        private bool ReadRecorder()
        {
            if (!CheckTokenAndUpdate())
            {
                // Without a token there is no talking to Panopto, which is offline as far as this
                // room is concerned, whether the server is down or the credentials are missing.
                _monitor.SetOnlineStatus(false);
                IsOnline.FireUpdate();
                return false;
            }

            if (String.IsNullOrEmpty(Name))
            {
                Debug.Console(1, this, "Cannot poll recorder, recorder name is not set");
                return false;
            }

            var found = GetRecorder(Name, _url, _token);

            if (found == null)
            {
                // The read failed rather than finding nothing. Keep what we knew: replacing it
                // with an empty recorder turned every dropped request into Offline and back, and
                // threw away the id. The monitor clears it if this goes on.
                return !_recorder.Id.Equals(Guid.Empty);
            }

            _recorder = found;

            RecorderStatusInt.FireUpdate();

            Debug.Console(2, this, "Recorder Status:\r{0}", JsonConvert.SerializeObject(_recorder, Formatting.Indented));
            return !_recorder.Id.Equals(Guid.Empty);
        }

        public void StartRecording()
        {
            if (!CheckTokenAndUpdate())
            {
                this.LogWarning("Cannot start recording; no token");
                return;
            }

            if (_recorder.Id.Equals(Guid.Empty) && !PollRecorder())
            {
                this.LogWarning("Cannot start recording; recorder '{0}' not found", Name);
                return;
            }

            var folder = _recorder.DefaultRecordingFolder;

            const string path = "/Panopto/api/v1/scheduledRecordings?resolveConflicts=false";
            var url = String.Format("{0}{1}", _url, path);

            var body = new StartRecordingRequest
            {
                Name = Name + " " + DateTime.Now.ToString("g"),
                Description = Name + " " + DateTime.Now.ToString("g"),
                Recorders = new List<Recorder> { new Recorder { RemoteRecorderId = _recorder.Id } },
                StartTime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(_defaultLength),
                FolderId = folder != null ? folder.Id : Guid.Empty
            };

            var request = GetDefaultRequestWithAuthHeaders(url, _token, RequestType.Post);

            request.ContentString = JsonConvert.SerializeObject(body);
            request.Header.AddHeader(new HttpsHeader("Content-Type", "application/json"));

            Debug.Console(1, this, "Attempting to start recording:{0}]\r{1}", request.Url.Url, request.ContentString);

                try
                {
                    var result = Send(request);
                    ProcessCurrentRecording(result);
                }
                catch (Exception ex)
                {
                    Debug.Console(1, this, "Error starting recording {0}", ex.Message);
                }
            
        }

        public void StopRecording()
        {
            if (!CheckTokenAndUpdate())
            {
                this.LogWarning("Cannot stop recording; no token");
                return;
            }

            if (_recorder.Id.Equals(Guid.Empty) && !PollRecorder())
                return;

            if (_currentRecordingId == Guid.Empty)
            {
                Debug.Console(1, this, "Cannot stop recording, current recording id is not set");
                return;
            }

            const string path = "{0}/Panopto/api/v1/scheduledRecordings/{1}";
            var url = String.Format(path, _url, _currentRecordingId);

            var body = new
            {
                EndTime = DateTime.UtcNow,
            };

            var request = GetDefaultRequestWithAuthHeaders(url, _token, RequestType.Put);

            request.ContentString = JsonConvert.SerializeObject(body);
            request.Header.AddHeader(new HttpsHeader("Content-Type", "application/json"));

            Debug.Console(1, this, "Attempting to stop recording:{0}\r{1}", request.Url.Url, request.ContentString);

                try
                {
                    var result = Send(request);
                    ProcessCurrentRecording(result);
                }
                catch (Exception ex)
                {
                    Debug.Console(1, this, "Error stopping recording {0}", ex.Message);
                }
            
        }

        public void PauseRecording()
        {
            throw new NotImplementedException();
        }

        public void ResumeRecording()
        {
            throw new NotImplementedException();
        }

        public void ExtendRecording()
        {
            const int defaultExtend = 15;
            ExtendRecording(defaultExtend);
        }

        public void ExtendRecording(int minutes)
        {
            if (!CheckTokenAndUpdate())
            {
                this.LogWarning("Cannot extend recording; no token");
                return;
            }

            if (_recorder.Id.Equals(Guid.Empty) && !PollRecorder())
                return;

            if (_currentRecordingId == Guid.Empty)
            {
                Debug.Console(1, this, "Cannot extend recording, current recording id is not set");
                return;
            }

            const string path = "{0}/Panopto/api/v1/scheduledRecordings/{1}?resolveConflicts=false";
            var url = String.Format(path, _url, _currentRecordingId);

            var request = GetDefaultRequestWithAuthHeaders(url, _token, RequestType.Put);
            var body = new
            {
                // Convert to UTC here, as StartRecording and StopRecording already send UTC.
                // _currentRecordingEndTime is local time; left local, the serializer converts
                // it with the wrong offset on 4-series processors (-04:00 for EST in December),
                // so Extend moved the end time back 45 minutes instead of forward 15.
                EndTime = _currentRecordingEndTime.ToUniversalTime().AddMinutes(minutes)
            };

            request.ContentString = JsonConvert.SerializeObject(body);
            request.Header.AddHeader(new HttpsHeader("Content-Type", "application/json"));

            Debug.Console(1, this, "Attempting to extend recording:{0} {1}", request.Url.Url, request.ContentString);
                try
                {
                    var result = Send(request);
                    ProcessCurrentRecording(result);
                }
                catch (Exception ex)
                {
                    Debug.Console(1, this, "Error extending recording {0}", ex.Message);
                }
           
        }

        /// <summary>
        /// Read the recording this device started. One at a time, like <see cref="PollRecorder"/>.
        /// </summary>
        public void PollCurrentRecording()
        {
            if (System.Threading.Interlocked.Exchange(ref _pollingRecording, 1) == 1)
                return;

            try
            {
                if (_recorder.Id == Guid.Empty && !PollRecorder())
                    return;

                if (_currentRecordingId == Guid.Empty)
                {
                    Debug.Console(2, this, "No current recording to read");
                    return;
                }

                if (!CheckTokenAndUpdate())
                {
                    _recordingTimer.Reset(5000);
                    return;
                }

                const string path = "{0}/Panopto/api/v1/scheduledRecordings/{1}";
                var url = String.Format(path, _url, _currentRecordingId);

                var request = GetDefaultRequestWithAuthHeaders(url, _token, RequestType.Get);

                Debug.Console(2, this, "Polling current recording:{0}", url);

                ProcessCurrentRecording(Send(request));
            }
            catch (Exception ex)
            {
                Debug.Console(1, this, "Error polling recording {0}", ex.Message);
                _recordingTimer.Reset(5000);
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _pollingRecording, 0);
            }
        }

        /// <summary>
        /// The status code and body of a reply, read while the client was still ours.
        /// </summary>
        public class PanoptoReply
        {
            public int Code { get; set; }
            public string Content { get; set; }
        }

        /// <summary>
        /// Send a request and read its reply in full, or null if nothing came back.
        /// </summary>
        /// <remarks>
        /// A 401 drops the token, so the next call fetches a new one rather than failing until the
        /// expiry timer would have: a token can be revoked or expire early on the server's side.
        /// </remarks>
        private PanoptoReply Send(HttpsClientRequest request)
        {
            PanoptoReply reply;

            lock (_clientLock)
            {
                try
                {
                    Client.PeerVerification = false;
                    var response = Client.Dispatch(request);

                    // Read the reply before letting go of the client: the next request to run
                    // on it resets the response, and a body read after that comes back empty.
                    reply = response == null
                        ? null
                        : new PanoptoReply { Code = response.Code, Content = response.ContentString };
                }
                catch (Exception ex)
                {
                    // Debug, not an error: an unreachable server fails every request of every
                    // poll, and the communication monitor says so once when it goes offline.
                    Debug.Console(1, this, "{0} {1} failed: {2}", request.RequestType, request.Url.Url, ex.Message);
                    return null;
                }
            }

            if (reply != null && reply.Code == 401)
            {
                Debug.Console(1, this, "Panopto refused the token; fetching a new one next time");
                _token = String.Empty;
            }

            return reply;
        }

        public void ProcessCurrentRecording(PanoptoReply response)
        {
            if (response == null)
            {
                // Keep polling: this timer is only restarted from here, so returning
                // without a reset stopped recording updates for good.
                Debug.Console(1, this, "Error processing recording... no response");
                _recordingTimer.Reset(5000);
                return;
            }

            if (response.Code == 404)
            {
                // The session is gone. This used to fall into the branch below and ask again every
                // five seconds for as long as the processor stayed up.
                this.LogInformation("Recording {0} no longer exists; clearing", _currentRecordingId);
                ClearCurrentRecording();
            }
            else if (response.Code != 200)
            {
                Debug.Console(1, this, "Error processing recording... Code:{0}\r{1}", response.Code, response.Content);
                _recordingTimer.Reset(5000);
            }
            else
            {
                {
                    // An empty or unexpected reply is logged as it came, rather than throwing
                    // here and losing the recording's id.
                    var content = response.Content;
                    var currentRecording = String.IsNullOrEmpty(content)
                        ? null
                        : JsonConvert.DeserializeObject<ScheduledRecording>(content);

                    if (currentRecording == null)
                    {
                        Debug.Console(1, this, "Error processing recording... Code:{0}, no recording in reply:\r{1}", response.Code, content);
                        _recordingTimer.Reset(5000);
                        return;
                    }

                    Debug.Console(2, this, "Processing recording...\r{0}", JsonConvert.SerializeObject(currentRecording, Formatting.Indented));
                    Debug.Console(2, this, "Start time:{0}", currentRecording.StartTime.ToShortTimeString());
                    Debug.Console(2, this, "End time:{0}", currentRecording.EndTime.ToShortTimeString());

                    if (DateTime.UtcNow >= currentRecording.EndTime.ToUniversalTime())
                    {
                        Debug.Console(1, this, "Recording is over... clearing");
                        ClearCurrentRecording();
                    }
                    else
                    {
                        _currentRecordingId = currentRecording.Id;
                        _currentRecordingName = currentRecording.Name;
                        _currentRecordingStartTime = currentRecording.StartTime;
                        _currentRecordingEndTime = currentRecording.EndTime;
                        _recordingTimer.Reset(5000);
                    }
                }
            }

            CurrentRecordingStartTime.FireUpdate();
            CurrentRecordingEndTime.FireUpdate();
            CurrentRecordingName.FireUpdate();
            CurrentRecordingId.FireUpdate();
        }

        private void ClearCurrentRecording()
        {
            _currentRecordingId = Guid.Empty;
            _currentRecordingName = String.Empty;
            _recordingTimer.Stop();
        }

        /// <summary>
        /// Search for the recorder by name.
        /// </summary>
        /// <returns>The recorder; an empty <see cref="RecoderInfo"/> when the search worked and
        /// found no such recorder; or null when the search itself failed. The last two used to be
        /// the same answer, so a failed request wiped the recorder.</returns>
        public RecoderInfo GetRecorder(string name, string url, string token)
        {
            if (String.IsNullOrEmpty(name) || String.IsNullOrEmpty(token))
                return null;

            const string path = "/Panopto/api/v1/remoteRecorders/search";
            var fullUrl = String.Format("{0}{1}?searchQuery={2}", url, path, Uri.EscapeDataString(name));

            Debug.Console(2, this, "Searching for recorder name:{0}...", name);

            var response = Send(GetDefaultRequestWithAuthHeaders(fullUrl, token, RequestType.Get));

            if (response == null || response.Code != 200)
            {
                if (response != null)
                    Debug.Console(1, this, "Recorder search failed... Code:{0}\r{1}", response.Code, response.Content);

                _monitor.SetOnlineStatus(false);
                IsOnline.FireUpdate();
                return null;
            }

            _monitor.SetOnlineStatus(true);
            IsOnline.FireUpdate();

            try
            {
                var found = ParseRecordingInfo(name, response);
                if (found == null)
                    Debug.Console(1, this, "Recorder search reply has no results:\r{0}", response.Content);
                return found;
            }
            catch (Exception ex)
            {
                Debug.Console(1, this, "Unreadable recorder search: {0}", ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Pick the named recorder out of a search reply. Null when the reply is not a search
        /// result; an empty <see cref="RecoderInfo"/> when it is and the recorder is not in it.
        /// </summary>
        public static RecoderInfo ParseRecordingInfo(string name, PanoptoReply response)
        {
            if (response == null || String.IsNullOrEmpty(response.Content))
                return null;

            var results = JsonConvert.DeserializeObject<RemoteRecoderSearchResult>(response.Content);

            if (results == null || results.Results == null)
                return null;

            return results.Results.FirstOrDefault(r => r.Name != null && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ??
                   new RecoderInfo();
        }

        public static HttpsClientRequest GetDefaultRequestWithAuthHeaders(string url, string token, RequestType type)
        {
            var request = new HttpsClientRequest { RequestType = type };
            request.Header.AddHeader(new HttpsHeader("Authorization", "Bearer " + token));
            request.Url.Parse(url);
            return request;
        }

        public override void LinkToApi(BasicTriList trilist, uint joinStart, string joinMapKey, EiscApiAdvanced bridge)
        {
            var joinMap = new PanoptoCloudControllerJoinMap(joinStart);
            if (bridge != null)
                bridge.AddJoinMap(Key, joinMap);

            const int defaultLengthIncrement = 5;

            trilist.SetSigTrueAction(joinMap.Start.JoinNumber, StartRecording);
            trilist.SetSigTrueAction(joinMap.Stop.JoinNumber, StopRecording);
            trilist.SetSigTrueAction(joinMap.Pause.JoinNumber, PauseRecording);
            trilist.SetSigTrueAction(joinMap.Resume.JoinNumber, ResumeRecording);
            trilist.SetSigTrueAction(joinMap.Extend.JoinNumber, ExtendRecording);
            trilist.SetSigTrueAction(joinMap.IncLength.JoinNumber, () => IncrementDefaultLength(defaultLengthIncrement));
            trilist.SetSigTrueAction(joinMap.DecLength.JoinNumber, () => DecrementDefaultLength(defaultLengthIncrement));
            trilist.SetUShortSigAction(joinMap.DefaultRecordingLength.JoinNumber, SetDefaultLength);
            trilist.SetStringSigAction(joinMap.RecorderName.JoinNumber, SetDeviceName);

            IsOnline.LinkInputSig(trilist.BooleanInput[joinMap.RecorderOnline.JoinNumber]);
            IsRecording.LinkInputSig(trilist.BooleanInput[joinMap.IsRecording.JoinNumber]);
            IsPaused.LinkInputSig(trilist.BooleanInput[joinMap.IsPaused.JoinNumber]);
            NextRecordingExists.LinkInputSig(trilist.BooleanInput[joinMap.NextRecordingExists.JoinNumber]);
            DefaultLength.LinkInputSig(trilist.UShortInput[joinMap.DefaultRecordingLength.JoinNumber]);
            NameFeedback.LinkInputSig(trilist.StringInput[joinMap.RecorderName.JoinNumber]);
            CurrentRecordingId.LinkInputSig(trilist.StringInput[joinMap.CurrentRecordingId.JoinNumber]);
            CurrentRecordingName.LinkInputSig(trilist.StringInput[joinMap.CurrentRecordingName.JoinNumber]);
            CurrentRecordingStartTime.LinkInputSig(trilist.StringInput[joinMap.CurrentRecordingStartTime.JoinNumber]);
            CurrentRecordingEndTime.LinkInputSig(trilist.StringInput[joinMap.CurrentRecordingEndTime.JoinNumber]);
            CurrentRecordingLength.LinkInputSig(trilist.StringInput[joinMap.CurrentRecordingLength.JoinNumber]);
            CurrentRecordingMinutesRemaining.LinkInputSig(trilist.StringInput[joinMap.CurrentRecordingMinutesRemaining.JoinNumber]);
        }

        public StatusMonitorBase CommunicationMonitor { get { return _monitor; } }

        public class PanoptoCloudControllerProperties 
        {
            public string Url { get; set; }
            public string Username { get; set; }
            public string Password { get; set; }
            public string ClientId { get; set; }
            public string ClientSecret { get; set; }
        }
    }
}

