using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using AscNet.GameServer.Handlers;
using AscNet.GameServer.P2P;

namespace AscNet.GameServer.Commands
{
    [CommandName("p2p")]
    internal class P2PCommand : Command
    {
        public P2PCommand(Session session, string[] args, bool validate = true) : base(session, args, validate) { }

        public override string Help => "Manage federated P2P multiplayer (status|id|peers|add <node_id>|remove <node_id>|check|sanitize).";

        [Argument(0, @"^(status|id|peers|add|remove|check|sanitize)$", "Operation: status, id, peers, add, remove, check, or sanitize")]
        string Op { get; set; } = string.Empty;

        [Argument(1, @"^\S+\z", "Target peer NodeId (required for add/remove)", ArgumentFlags.Optional)]
        string? TargetPeerId { get; set; }

        public override void Execute()
        {
            if (Op == "check")
            {
                List<string> violations = CompetitiveLegitimacy.ValidateAllOwned(session);
                if (violations.Count == 0)
                    throw new CommandMessageCallbackException("All owned characters, skills, gear, and CUBs are within authoritative game limits.");
                string preview = string.Join("; ", violations.Take(5));
                string suffix = violations.Count > 5 ? $" (+{violations.Count - 5} more)" : string.Empty;
                throw new CommandMessageCallbackException($"Found {violations.Count} over-cap entry/entries (run /p2p sanitize to clamp): {preview}{suffix}");
            }

            if (Op == "sanitize")
            {
                int fixes = CompetitiveLegitimacy.SanitizeAccount(session, out List<CharacterData> chars, out List<EquipData> equips, out List<PartnerData> partners);
                if (fixes == 0)
                    throw new CommandMessageCallbackException("Nothing to sanitize: all characters, skills, gear, and CUBs are already within game limits.");
                session.character.SaveChecked();
                if (chars.Count > 0)
                    session.SendPush(new NotifyCharacterDataList { CharacterDataList = chars });
                if (equips.Count > 0)
                    session.SendPush(new NotifyEquipDataList { EquipDataList = equips });
                if (partners.Count > 0)
                    session.SendPush(new NotifyPartnerDataList { PartnerDataList = partners, OperateTypes = Enumerable.Repeat(2, partners.Count).ToList() });
                throw new CommandMessageCallbackException($"Sanitized {fixes} over-cap field(s) across {chars.Count} character(s), {equips.Count} equip(s), and {partners.Count} CUB(s).");
            }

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
                    string uidPart = P2PBridge.IsConnected && P2PBridge.SyntheticUid > 0
                        ? $" | UID: {P2PBridge.SyntheticUid}"
                        : string.Empty;
                    throw new CommandMessageCallbackException($"P2P {state} | NodeId: {nodeId}{uidPart} | Peers: {peerCount}");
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
                    if (!P2PBridge.IsValidNodeId(TargetPeerId))
                        throw new CommandMessageCallbackException($"Invalid NodeId '{TargetPeerId}'. Expected a 64-character hex NodeId from /p2p id. To add a friend in-game, use Friends -> Add a contact with their P2P UID (from /p2p peers).");
                    string normalized = TargetPeerId.Trim().ToLowerInvariant();
                    if (string.Equals(normalized, P2PBridge.NodeId, StringComparison.OrdinalIgnoreCase))
                        throw new CommandMessageCallbackException("Cannot add your own NodeId as a peer.");
                    if (!P2PBridge.AddPeer(normalized))
                        throw new CommandMessageCallbackException("P2P sidecar is not connected.");
                    throw new CommandMessageCallbackException($"Added P2P peer {normalized}.");
                }
                case "remove":
                {
                    if (string.IsNullOrWhiteSpace(TargetPeerId))
                        throw new CommandMessageCallbackException("Usage: /p2p remove <node_id>");
                    if (!P2PBridge.IsValidNodeId(TargetPeerId))
                        throw new CommandMessageCallbackException($"Invalid NodeId '{TargetPeerId}'. Expected a 64-character hex NodeId.");
                    string normalized = TargetPeerId.Trim().ToLowerInvariant();
                    if (!P2PBridge.RemovePeer(normalized))
                        throw new CommandMessageCallbackException("P2P sidecar is not connected.");
                    throw new CommandMessageCallbackException($"Removed P2P peer {normalized}.");
                }
            }
        }
    }
}
