using System;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;
using Lidgren.Network;
using Microsoft.Xna.Framework;

// Metadata required by the game's plugin loader (see Barotrauma.Plugins.PluginLoader.GetMetadata)
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyCompany("don-pardon42")]
[assembly: AssemblyMetadata("GameVersion", "1.15.34.1")]
[assembly: AssemblyMetadata("RepositoryUrl", "https://github.com/don-pardon42/barotrauma-dual-networking")]

// The networking classes are internal to the game: let the runtime skip access checks to them
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("DedicatedServer")]
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("BarotraumaCore")]

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName) { AssemblyName = assemblyName; }
        public string AssemblyName { get; }
    }
}

namespace DualNetworking
{
    /// <summary>
    /// When the server is hosted from the game it only uses Steam/EOS P2P (P2PServerPeer).
    /// This plugin starts a companion LidgrenServerPeer next to it, so players can also join
    /// directly by LAN/IP address. Both peers report to the same GameServer callbacks;
    /// outgoing traffic is routed to the peer that owns the connection.
    /// </summary>
    public sealed class DualNetworkingPlugin : IBarotraumaPlugin
    {
        private const string PackageName = "DualNetworking";
        private const string HarmonyId = "dualnetworking.p2p.lan";

        private static readonly FieldInfo CallbacksField = AccessTools.Field(typeof(ServerPeer), "callbacks");
        private static readonly FieldInfo P2PStartedField = AccessTools.Field(typeof(P2PServerPeer), "started");
        private static readonly FieldInfo NetPeerConfigField = AccessTools.Field(typeof(LidgrenServerPeer), "netPeerConfiguration");
        private static readonly PropertyInfo RequireAuthProperty = AccessTools.Property(typeof(ServerSettings), nameof(ServerSettings.RequireAuthentication));

        private static int lanPort;
        private static bool allowUnauthenticatedLan = true;

        /// <summary>The LAN peer and the P2P peer it is attached to (there is only one server per process).</summary>
        private static LidgrenServerPeer lanPeer;
        private static P2PServerPeer hostPeer;

        private Harmony harmony;

        public void Init()
        {
            LoadConfig();

            harmony = new Harmony(HarmonyId);
            Patch(typeof(P2PServerPeer), "Start", postfix: nameof(P2PStartPostfix));
            Patch(typeof(P2PServerPeer), "Update", postfix: nameof(P2PUpdatePostfix));
            Patch(typeof(P2PServerPeer), "Send", prefix: nameof(P2PSendPrefix));
            Patch(typeof(P2PServerPeer), "Disconnect", prefix: nameof(P2PDisconnectPrefix));
            Patch(typeof(P2PServerPeer), "Close", prefix: nameof(P2PClosePrefix));
            Patch(typeof(LidgrenServerPeer), "HandleConnection", prefix: nameof(LanHandleConnectionPrefix));
            Patch(typeof(LidgrenServerPeer), "ProcessAuthTicket", prefix: nameof(LanProcessAuthPrefix), finalizer: nameof(LanProcessAuthFinalizer));

            // The plugin may be loaded after the server has already started
            if (GameMain.Server?.ServerPeer is P2PServerPeer p2p && (bool)P2PStartedField.GetValue(p2p))
            {
                AttachLanPeer(p2p);
            }
        }

        public void OnContentLoaded() { }

        public void Dispose()
        {
            DetachLanPeer();
            harmony?.UnpatchSelf();
            harmony = null;
        }

        private void Patch(Type type, string methodName, string prefix = null, string postfix = null, string finalizer = null)
        {
            MethodInfo original = AccessTools.Method(type, methodName);
            if (original == null)
            {
                Log($"Method {type.Name}.{methodName} not found, the mod may be incompatible with this game version.", Color.Red);
                return;
            }
            harmony.Patch(original,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(DualNetworkingPlugin), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(DualNetworkingPlugin), postfix),
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(DualNetworkingPlugin), finalizer));
        }

        private static void LoadConfig()
        {
            try
            {
                var package = ContentPackageManager.EnabledPackages.All.FirstOrDefault(p => p.Name == PackageName);
                if (package == null) { return; }
                string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(package.Path), "Config", "DualNetworking.xml");
                if (!System.IO.File.Exists(path)) { return; }

                XElement root = XDocument.Load(path).Root;
                if (int.TryParse(root?.Attribute("LanPort")?.Value, out int port)) { lanPort = port; }
                if (bool.TryParse(root?.Attribute("AllowUnauthenticatedLan")?.Value, out bool allow)) { allowUnauthenticatedLan = allow; }
            }
            catch (Exception e)
            {
                Log($"Failed to load config: {e.Message}", Color.Red);
            }
        }

        private static void Log(string msg, Color color)
        {
            DebugConsole.NewMessage($"[DualNetworking] {msg}", color);
        }

        private static void AttachLanPeer(P2PServerPeer p2p)
        {
            if (lanPeer != null) { DetachLanPeer(); }

            var callbacks = (ServerPeer.Callbacks)CallbacksField.GetValue(p2p);
            // Shutting down the LAN peer must not close the whole server, the P2P peer is responsible for that
            var lanCallbacks = callbacks with { OnShutdown = () => { } };

            var peer = new LidgrenServerPeer(Option.None, GameMain.Server.ServerSettings, lanCallbacks);
            var netConfig = (NetPeerConfiguration)NetPeerConfigField.GetValue(peer);
            if (lanPort > 0) { netConfig.Port = lanPort; }

            try
            {
                peer.Start();
            }
            catch (Exception e)
            {
                Log($"Failed to open LAN port {netConfig.Port}: {e.Message}", Color.Red);
                return;
            }

            lanPeer = peer;
            hostPeer = p2p;
            Log($"LAN/IP connections are accepted on UDP port {netConfig.Port} in addition to P2P.", Color.LightGreen);
            GameServer.Log($"DualNetworking: listening for LAN/IP connections on UDP port {netConfig.Port}.", ServerLog.MessageType.ServerMessage);
        }

        private static void DetachLanPeer()
        {
            var peer = lanPeer;
            lanPeer = null;
            hostPeer = null;
            try
            {
                peer?.Close();
            }
            catch (Exception e)
            {
                Log($"Error while closing the LAN peer: {e.Message}", Color.Red);
            }
        }

        private static bool IsLanConnection(P2PServerPeer instance, NetworkConnection conn)
            => lanPeer != null && instance == hostPeer && conn is LidgrenConnection;

        public static void P2PStartPostfix(P2PServerPeer __instance)
        {
            AttachLanPeer(__instance);
        }

        public static void P2PUpdatePostfix(P2PServerPeer __instance, float deltaTime)
        {
            if (lanPeer == null || __instance != hostPeer) { return; }
            try
            {
                lanPeer.Update(deltaTime);
            }
            catch (Exception e)
            {
                Log($"LAN peer update failed: {e.Message}", Color.Red);
            }
        }

        public static bool P2PSendPrefix(P2PServerPeer __instance, IWriteMessage msg, NetworkConnection conn, DeliveryMethod deliveryMethod, bool compressPastThreshold)
        {
            if (!IsLanConnection(__instance, conn)) { return true; }
            lanPeer.Send(msg, conn, deliveryMethod, compressPastThreshold);
            return false;
        }

        public static bool P2PDisconnectPrefix(P2PServerPeer __instance, NetworkConnection conn, PeerDisconnectPacket peerDisconnectPacket)
        {
            if (!IsLanConnection(__instance, conn)) { return true; }
            lanPeer.Disconnect(conn, peerDisconnectPacket);
            return false;
        }

        public static void P2PClosePrefix(P2PServerPeer __instance)
        {
            if (__instance == hostPeer) { DetachLanPeer(); }
        }

        /// <summary>Each peer only counts its own clients, so enforce the player limit across both.</summary>
        public static bool LanHandleConnectionPrefix(LidgrenServerPeer __instance, NetIncomingMessage inc)
        {
            if (__instance != lanPeer || GameMain.Server == null) { return true; }
            if (GameMain.Server.ConnectedClients.Count < GameMain.Server.ServerSettings.MaxPlayers) { return true; }

            inc.SenderConnection.Deny(PeerDisconnectPacket.WithReason(DisconnectReason.ServerFull).ToLidgrenStringRepresentation());
            return false;
        }

        /// <summary>
        /// A server hosted from the game isn't registered as a Steam game server, so it usually has no way
        /// to verify the tickets of LAN clients. Optionally let them in unauthenticated, like a server with
        /// RequireAuthentication=false would (only for the LAN peer, P2P clients are verified by the host).
        /// </summary>
        public static void LanProcessAuthPrefix(LidgrenServerPeer __instance, out bool __state)
        {
            __state = false;
            if (__instance != lanPeer || !allowUnauthenticatedLan) { return; }

            var settings = GameMain.Server?.ServerSettings;
            if (settings == null || !settings.RequireAuthentication) { return; }

            RequireAuthProperty.SetValue(settings, false);
            __state = true;
        }

        public static Exception LanProcessAuthFinalizer(Exception __exception, bool __state)
        {
            if (__state && GameMain.Server?.ServerSettings is { } settings)
            {
                RequireAuthProperty.SetValue(settings, true);
            }
            return __exception;
        }
    }
}
