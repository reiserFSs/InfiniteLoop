using AscNet.GameServer.P2P;

namespace AscNet.GameServer.Commands
{
    [CommandName("p2p")]
    internal class P2PCommand : Command
    {
        public P2PCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help => "Manage federated P2P multiplayer (status|id|peers|add <node_id>|remove <node_id>).";

        [Argument(0, @"^(status|id|peers|add|remove)$", "Operation: status, id, peers, add, or remove")]
        string Op { get; set; } = string.Empty;

        [Argument(1, @"^[0-9a-zA-Z]+$", "Target peer NodeId (required for add/remove)", ArgumentFlags.Optional)]
        string? TargetPeerId { get; set; }

        public override void Execute()
        {
            if (!P2PBridge.IsEnabled)
                throw new CommandMessageCallbackException("P2P is disabled (set P2P.Enabled = true in config.json and start ascnet-p2p).");

            switch (Op)
            {
                case "id":
                case "status":
                {
                    string state = P2PBridge.IsConnected ? "connected" : "disconnected";
                    string nodeId = P2PBridge.NodeId ?? "(waiting for sidecar)";
                    int peerCount = P2PBridge.SnapshotPeers().Count;
                    throw new CommandMessageCallbackException($"P2P {state} | NodeId: {nodeId} | Peers: {peerCount}");
                }
                case "peers":
                {
                    IReadOnlyList<P2PPeerRecord> peers = P2PBridge.SnapshotPeers();
                    if (peers.Count == 0)
                        throw new CommandMessageCallbackException("No P2P peers yet. Add a friend with /p2p add <node_id>.");
                    string lines = string.Join(", ", peers.Select(p =>
                        $"{p.Profile?.Name ?? p.PeerId[..Math.Min(8, p.PeerId.Length)]} (uid={p.Uid}, {(p.Online ? "online" : "offline")})"));
                    throw new CommandMessageCallbackException($"P2P peers ({peers.Count}): {lines}");
                }
                case "add":
                {
                    if (string.IsNullOrWhiteSpace(TargetPeerId))
                        throw new CommandMessageCallbackException("Usage: /p2p add <node_id>");
                    if (!P2PBridge.AddPeer(TargetPeerId))
                        throw new CommandMessageCallbackException("P2P sidecar is not connected.");
                    throw new CommandMessageCallbackException($"Added P2P peer {TargetPeerId}.");
                }
                case "remove":
                {
                    if (string.IsNullOrWhiteSpace(TargetPeerId))
                        throw new CommandMessageCallbackException("Usage: /p2p remove <node_id>");
                    if (!P2PBridge.RemovePeer(TargetPeerId))
                        throw new CommandMessageCallbackException("P2P sidecar is not connected.");
                    throw new CommandMessageCallbackException($"Removed P2P peer {TargetPeerId}.");
                }
            }
        }
    }
}
