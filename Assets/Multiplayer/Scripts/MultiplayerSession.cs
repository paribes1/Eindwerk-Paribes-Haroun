using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Eindwerk.PlayerMechanics;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;

namespace Eindwerk.Multiplayer
{
    /// <summary>
    /// Beheert LAN, een aparte server, verbindingen en de startplaatsen.
    /// Hiervoor zijn geen account of externe netwerkdiensten nodig.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MultiplayerSession : MonoBehaviour
    {
        private const string ProtocolToken = "EindwerkPlayerMechanics-v1";
        private static readonly string[] ModeLabels = { "LAN", "Client-server" };

        // Een LAN-host speelt zelf mee en beheert de sessie. Een aparte server beheert de sessie zonder zelf te spelen.
        // Een client voert het IP-adres en de poort van de host of server in om te verbinden.
        public enum ConnectionMode
        {
            Lan,
            ClientServer
        }

        private enum SessionRole
        {
            Host,
            Client,
            Server
        }

        // Via de Inspector worden onderdelen uit de scene gekoppeld.
        // Netcode beheert de spelers. UnityTransport verstuurt de gegevens tussen toestellen.
        [Header("Scene references")]
        [SerializeField] private NetworkManager networkManager;
        [SerializeField] private UnityTransport transport;
        [SerializeField] private GameObject playerPrefab;
        [SerializeField] private Camera spectatorCamera;
        [SerializeField] private Transform[] spawnPoints = Array.Empty<Transform>();

        [Header("Netwerkinstellingen")]
        [SerializeField] private ConnectionMode connectionMode;
        [SerializeField] private string address = "127.0.0.1";
        [SerializeField] private ushort port = 7777;
        [SerializeField, Range(1, 32)] private int maximumPlayers = 8;
        [SerializeField, Min(3f)] private float connectTimeout = 12f;

        // Netcode geeft elke verbinding een nummer. Dit overzicht onthoudt welke startplek bij dat nummer hoort.
        private readonly Dictionary<ulong, int> spawnSlots = new Dictionary<ulong, int>();
        private string portText = "7777";
        private string status = "Kies LAN of Client-server en start of verbind met een sessie.";
        private bool callbacksBound;
        private bool connecting;
        private bool requestedStop;
        private float connectStartedAt;
        private string localAddresses;
        private GUIStyle titleStyle;
        private GUIStyle bodyStyle;
        private GUIStyle smallStyle;
        private Vector2 menuScrollPosition;

        /// <summary>De melding die het sessiemenu toont.</summary>
        public string Status => status;
        /// <summary>Geeft aan of deze instantie een netwerksessie heeft gestart.</summary>
        public bool IsSessionActive => networkManager != null && networkManager.IsListening;
        /// <summary>Het maximale aantal spelers in een sessie.</summary>
        public int MaximumPlayers => maximumPlayers;
        public ConnectionMode Mode => connectionMode;

        // Tijdens het verbinden en afsluiten moet het menu bij de huidige sessie blijven.
        private bool SessionInProgress => networkManager != null
            && (networkManager.IsListening || connecting || networkManager.ShutdownInProgress);

        /// <summary>Kiest de opstelling voordat de verbinding start.</summary>
        public void SetConnectionMode(ConnectionMode mode)
        {
            if (IsSessionActive || connecting || (networkManager != null && networkManager.ShutdownInProgress))
                throw new InvalidOperationException("Stop eerst de huidige sessie.");
            if (mode != ConnectionMode.Lan && mode != ConnectionMode.ClientServer)
                throw new ArgumentOutOfRangeException(nameof(mode));
            connectionMode = mode;
        }

        /// <summary>Stelt het hostadres en de poort in voordat de verbinding start.</summary>
        public void SetEndpoint(string hostAddress, ushort udpPort)
        {
            if (IsSessionActive || connecting)
                throw new InvalidOperationException("Stop the session before changing its endpoint.");
            address = hostAddress;
            port = udpPort;
            portText = udpPort.ToString();
        }

        /// <summary>Controleert of een muisklik in het menu valt. De schermpositie begint linksonder.</summary>
        public bool IsPointerOverMenu(Vector2 screenPosition)
        {
            if (Application.isBatchMode || Cursor.lockState == CursorLockMode.Locked)
                return false;
            return GetPanelRect().Contains(new Vector2(screenPosition.x, Screen.height - screenPosition.y));
        }

        /// <summary>Koppelt de netwerkonderdelen, camera, spelerprefab en startplaatsen.</summary>
        public void Configure(NetworkManager manager, UnityTransport unityTransport,
            GameObject capsulePrefab, Camera overviewCamera, Transform[] points)
        {
            networkManager = manager;
            transport = unityTransport;
            playerPrefab = capsulePrefab;
            spectatorCamera = overviewCamera;
            spawnPoints = points ?? Array.Empty<Transform>();
        }

        private void Start()
        {
            portText = port.ToString();
            localAddresses = GetLocalAddresses();
            if (!BindCallbacks())
                status = "Configuratie ontbreekt: NetworkManager, UnityTransport of spelerprefab.";
            SetSpectatorCamera(true);
            StartFromCommandLine();
        }

        // Netcode roept deze methodes op bij gebeurtenissen zoals verbinden of vertrekken.
        // We registreren ze één keer, ook als je in hetzelfde menu meerdere sessies start.
        private bool BindCallbacks()
        {
            if (networkManager == null || transport == null || playerPrefab == null)
                return false;
            if (callbacksBound)
                return true;

            networkManager.ConnectionApprovalCallback += ApproveConnection;
            networkManager.OnClientConnectedCallback += OnClientConnected;
            networkManager.OnClientDisconnectCallback += OnClientDisconnected;
            networkManager.OnTransportFailure += OnTransportFailure;
            networkManager.OnClientStopped += OnSessionStopped;
            networkManager.OnServerStopped += OnSessionStopped;
            callbacksBound = true;
            return true;
        }

        /// <summary>Start een server met een lokale speler.</summary>
        public bool StartHost() => StartSession(SessionRole.Host);
        /// <summary>Verbindt een lokale speler met het ingestelde hostadres.</summary>
        public bool StartClient() => StartSession(SessionRole.Client);
        /// <summary>Start alleen een server, zonder lokale speler.</summary>
        public bool StartServer() => StartSession(SessionRole.Server);

        private bool StartSession(SessionRole role)
        {
            if (connectionMode == ConnectionMode.ClientServer && role == SessionRole.Host)
            {
                status = "Kies Server starten of Client verbinden bij client-server.";
                return false;
            }
            if (!BindCallbacks())
            {
                status = "Kan niet starten: de netwerkreferenties zijn niet ingesteld.";
                return false;
            }
            if (SessionInProgress)
                return false;
            if (!ushort.TryParse(portText, out ushort parsedPort) || parsedPort == 0)
            {
                status = "Vul een poort tussen 1 en 65535 in.";
                return false;
            }
            if (role == SessionRole.Client &&
                (!IPAddress.TryParse(address.Trim(), out IPAddress ip) || ip.AddressFamily != AddressFamily.InterNetwork))
            {
                status = "Vul het IPv4-adres van de host in, bijvoorbeeld 192.168.1.10.";
                return false;
            }

            port = parsedPort;
            address = address.Trim();
            requestedStop = false;
            connecting = role == SessionRole.Client;
            connectStartedAt = Time.unscaledTime;
            spawnSlots.Clear();
            ConfigureNetwork(role);

            try
            {
                bool started = role switch
                {
                    SessionRole.Host => networkManager.StartHost(),
                    SessionRole.Server => networkManager.StartServer(),
                    _ => networkManager.StartClient()
                };
                if (!started)
                {
                    connecting = false;
                    status = "Starten mislukt. Controleer of de poort al in gebruik is.";
                    networkManager.Shutdown();
                    return false;
                }

                status = role switch
                {
                    SessionRole.Host => $"Host actief op UDP-poort {port}.",
                    SessionRole.Server => $"Server actief op UDP-poort {port}, zonder lokale speler.",
                    _ => $"Verbinden met {address}:{port}..."
                };
                return true;
            }
            catch (Exception exception)
            {
                connecting = false;
                status = $"Starten mislukt: {exception.Message}";
                networkManager.Shutdown();
                Debug.LogException(exception, this);
                return false;
            }
        }

        private void ConfigureNetwork(SessionRole role)
        {
            var config = networkManager.NetworkConfig;
            config.PlayerPrefab = playerPrefab;
            config.NetworkTransport = transport;
            // De server controleert eerst de spelversie en de beschikbare plaatsen voordat een speler wordt aangemaakt.
            config.ConnectionApproval = true;
            config.ConnectionData = Encoding.UTF8.GetBytes(ProtocolToken);
            config.ProtocolVersion = 1;
            // Elke speler opent Map zelf. Netcode hoeft daarom geen scene te laden.
            config.EnableSceneManagement = false;
            config.TickRate = 30;

            // De server luistert op alle interfaces zodat ook andere pc's op het LAN kunnen verbinden.
            string serverAddress = role == SessionRole.Client ? address : "127.0.0.1";
            transport.SetConnectionData(serverAddress, port, "0.0.0.0");
        }

        /// <summary>Stopt de verbinding en toont de overzichtscamera en muis weer.</summary>
        public void StopSession()
        {
            requestedStop = true;
            connecting = false;
            status = "Sessie gestopt. Je kunt opnieuw verbinden of hosten.";
            if (networkManager != null)
                networkManager.Shutdown();
            spawnSlots.Clear();
            SetSpectatorCamera(true);
            ReleaseCursor();
        }

        private void Update()
        {
            if (networkManager == null)
                return;
            // Zolang dit toestel nog geen eigen personage heeft, kijk je door de overzichtscamera van de lobby.
            bool hasLocalPlayer = networkManager.IsClient && networkManager.IsConnectedClient
                && networkManager.LocalClient != null && networkManager.LocalClient.PlayerObject != null
                && networkManager.LocalClient.PlayerObject.IsSpawned;
            SetSpectatorCamera(!hasLocalPlayer);

            // De wachttijd gebruikt echte seconden en loopt dus door als de speltijd stilstaat.
            if (connecting && Time.unscaledTime - connectStartedAt > connectTimeout)
            {
                connecting = false;
                status = $"Geen verbinding binnen {connectTimeout:0} seconden. Controleer host, IPv4-adres, poort en firewall.";
                networkManager.Shutdown();
                ReleaseCursor();
            }
        }

        /// <summary>Controleert de projectversie en reserveert een vrije startplaats.</summary>
        private void ApproveConnection(NetworkManager.ConnectionApprovalRequest request,
            NetworkManager.ConnectionApprovalResponse response)
        {
            // Netcode gebruikt dit antwoord om te bepalen of deze verbinding wel of geen personage krijgt.
            response.Pending = false;
            response.CreatePlayerObject = false;
            if (request.Payload == null || Encoding.UTF8.GetString(request.Payload) != ProtocolToken)
            {
                response.Approved = false;
                response.Reason = "Andere versie van de player mechanics. Gebruik hetzelfde project en dezelfde build.";
                return;
            }

            // Een client houdt dezelfde startplaats zolang de verbinding actief is.
            if (!spawnSlots.TryGetValue(request.ClientNetworkId, out int slot))
            {
                slot = FindFreeSpawnSlot();
                if (slot < 0)
                {
                    response.Approved = false;
                    response.Reason = $"De sessie is vol. Er zijn maximaal {maximumPlayers} spelers.";
                    return;
                }
                spawnSlots.Add(request.ClientNetworkId, slot);
            }

            GetSpawnPose(slot, out Vector3 position, out Quaternion rotation);
            response.Approved = true;
            response.CreatePlayerObject = true;
            response.Position = position;
            response.Rotation = rotation;
        }

        private int FindFreeSpawnSlot()
        {
            for (int i = 0; i < maximumPlayers; i++)
            {
                if (!spawnSlots.ContainsValue(i))
                    return i;
            }
            return -1;
        }

        private void GetSpawnPose(int slot, out Vector3 position, out Quaternion rotation)
        {
            if (slot < spawnPoints.Length && spawnPoints[slot] != null)
            {
                position = spawnPoints[slot].position;
                rotation = spawnPoints[slot].rotation;
                return;
            }
            // Zonder handmatig ingestelde spawnpunten staan spelers in rijen van vier.
            int column = slot % 4;
            int row = slot / 4;
            position = new Vector3((column - 1.5f) * 3f, 0.1f, -4f - row * 3f);
            rotation = Quaternion.identity;
        }

        private void OnClientConnected(ulong clientId)
        {
            if (clientId == networkManager.LocalClientId)
            {
                connecting = false;
                status = networkManager.IsHost ? $"Host actief op UDP-poort {port}." : $"Verbonden met {address}:{port}.";
            }
        }

        private void OnClientDisconnected(ulong clientId)
        {
            // Na het vertrek komt de startplek vrij. Alleen het toestel dat zelf zijn verbinding verliest past zijn eigen menu aan.
            spawnSlots.Remove(clientId);
            if (clientId != networkManager.LocalClientId || networkManager.IsServer)
                return;
            connecting = false;
            if (!requestedStop)
            {
                string reason = networkManager.DisconnectReason;
                status = string.IsNullOrWhiteSpace(reason)
                    ? "Verbinding verbroken of host niet bereikbaar. Je kunt opnieuw verbinden."
                    : $"Verbinding geweigerd of verbroken: {reason}";
            }
            ReleaseCursor();
        }

        private void OnTransportFailure()
        {
            connecting = false;
            status = "Netwerkfout. Controleer of de UDP-poort vrij is en probeer opnieuw.";
        }

        private void OnSessionStopped(bool wasHost)
        {
            connecting = false;
            spawnSlots.Clear();
            SetSpectatorCamera(true);
            ReleaseCursor();
        }

        private static void ReleaseCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private void SetSpectatorCamera(bool active)
        {
            if (spectatorCamera == null)
                return;
            spectatorCamera.enabled = active;
            AudioListener listener = spectatorCamera.GetComponent<AudioListener>();
            if (listener != null)
                listener.enabled = active;
        }

        private void OnDestroy()
        {
            if (!callbacksBound || networkManager == null)
                return;
            networkManager.ConnectionApprovalCallback -= ApproveConnection;
            networkManager.OnClientConnectedCallback -= OnClientConnected;
            networkManager.OnClientDisconnectCallback -= OnClientDisconnected;
            networkManager.OnTransportFailure -= OnTransportFailure;
            networkManager.OnClientStopped -= OnSessionStopped;
            networkManager.OnServerStopped -= OnSessionStopped;
        }

        private static string GetLocalAddresses()
        {
            try
            {
                var addresses = new List<string>();
                foreach (IPAddress ip in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        addresses.Add(ip.ToString());
                }
                return addresses.Count > 0 ? string.Join(", ", addresses) : "Geen LAN-adres gevonden";
            }
            catch (SocketException)
            {
                return "LAN-adres niet beschikbaar";
            }
        }

        // Een launcher kan vooraf een rol, adres en poort meegeven. Zonder startargumenten kiest de speler zelf in het menu.
        private void StartFromCommandLine()
        {
            string[] arguments = Environment.GetCommandLineArgs();
            string startupRole = null;
            string connectionLayout = null;
            for (int i = 1; i + 1 < arguments.Length; i++)
            {
                switch (arguments[i])
                {
                    case "-connectionMode":
                        connectionLayout = arguments[++i].ToLowerInvariant();
                        break;
                    case "-networkMode":
                        startupRole = arguments[++i].ToLowerInvariant();
                        break;
                    case "-networkAddress":
                        address = arguments[++i];
                        break;
                    case "-networkPort":
                        portText = arguments[++i];
                        break;
                }
            }
            if (connectionLayout != null)
            {
                if (connectionLayout != "lan" && connectionLayout != "client-server")
                {
                    status = "Onbekende verbindingskeuze. Gebruik lan of client-server.";
                    return;
                }
                SetConnectionMode(connectionLayout == "lan" ? ConnectionMode.Lan : ConnectionMode.ClientServer);
            }
            if (connectionMode == ConnectionMode.ClientServer && startupRole == "host")
            {
                status = "Gebruik server of client bij een client-serveropstelling.";
                return;
            }
            if (startupRole == "host") StartHost();
            else if (startupRole == "client") StartClient();
            else if (startupRole == "server") StartServer();
        }

        private void OnGUI()
        {
            if (Application.isBatchMode)
                return;
            if (titleStyle == null)
            {
                titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 20, fontStyle = FontStyle.Bold };
                bodyStyle = new GUIStyle(GUI.skin.label) { wordWrap = true, fontSize = 13 };
                smallStyle = new GUIStyle(bodyStyle) { fontSize = 11 };
            }

            bool locked = Cursor.lockState == CursorLockMode.Locked;
            GUILayout.BeginArea(GetPanelRect(), GUI.skin.box);
            GUILayout.Label("MULTIPLAYER MECHANICS", titleStyle);
            GUILayout.Label(status, bodyStyle);
            if (locked)
            {
                GUILayout.Label("Escape: sessiemenu en instellingen openen", smallStyle);
                GUILayout.EndArea();
                return;
            }

            menuScrollPosition = GUILayout.BeginScrollView(menuScrollPosition);
            GUILayout.Space(7f);
            if (SessionInProgress)
                DrawActiveSessionMenu();
            else
                DrawConnectionMenu();

            GUILayout.Space(8f);
            GUILayout.Label("Instellingen", titleStyle);
            MechanicsHud.DrawMouseSensitivity();
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private void DrawConnectionMenu()
        {
            connectionMode = (ConnectionMode)GUILayout.Toolbar((int)connectionMode, ModeLabels);
            bool separateServer = connectionMode == ConnectionMode.ClientServer;
            GUILayout.Label(separateServer
                ? "Een aparte server beheert de sessie. Spelers verbinden als client."
                : "Een speler host de sessie en speelt zelf mee op het lokale netwerk.", smallStyle);
            GUILayout.Label("Host IPv4-adres", smallStyle);
            address = GUILayout.TextField(address, 64);
            GUILayout.Label("UDP-poort", smallStyle);
            portText = GUILayout.TextField(portText, 5);
            GUILayout.BeginHorizontal();
            string startButton = separateServer ? "Server starten" : "Host starten";
            if (GUILayout.Button(startButton, GUILayout.Height(32)))
            {
                if (separateServer)
                    StartServer();
                else
                    StartHost();
            }
            if (GUILayout.Button("Client verbinden", GUILayout.Height(32)))
                StartClient();
            GUILayout.EndHorizontal();
            GUILayout.Label($"Maximaal {maximumPlayers} spelers. Zelfde pc: 127.0.0.1.", smallStyle);
            GUILayout.Label($"Adressen van deze pc: {localAddresses}", smallStyle);
            GUILayout.Label("Open Map in elke instantie. Gebruik bij een tweede pc het IPv4-adres van de host en dezelfde poort.", smallStyle);
        }

        // De server kent alle verbindingen. Een client telt de personages die hij in de scene heeft ontvangen.
        private void DrawActiveSessionMenu()
        {
            int count = networkManager != null && networkManager.IsServer
                ? networkManager.ConnectedClientsIds.Count
                : FindObjectsByType<NetworkPlayer>().Length;
            GUILayout.Label($"Spelers: {count} / {maximumPlayers}   |   UDP {port}", bodyStyle);
            GUILayout.Label("Klik buiten dit paneel om de speler weer te besturen. Escape geeft de muis vrij.", smallStyle);
            if (GUILayout.Button(connecting ? "Verbinden annuleren" : "Sessie stoppen", GUILayout.Height(32)))
                StopSession();
        }

        private Rect GetPanelRect()
        {
            bool locked = Cursor.lockState == CursorLockMode.Locked;
            float menuHeight = locked ? 125f : SessionInProgress ? 260f : 440f;
            float height = Mathf.Min(Screen.height - 24f, menuHeight);
            return new Rect(12f, 12f, Mathf.Max(100f, Mathf.Min(440f, Screen.width - 24f)), height);
        }
    }
}
