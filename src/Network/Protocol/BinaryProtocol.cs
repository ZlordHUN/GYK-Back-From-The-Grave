using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Multiplayer wire/session compatibility. Change this only when builds can no
    /// longer safely exchange handshake, transport, save-transfer, or gameplay data.
    /// Product releases are versioned independently through Directory.Build.props.
    /// </summary>
    public static class CoopProtocol
    {
        // Revision 18 adds targeted shared-weather offers and applied/stale
        // receipts. The full GWTH payload and independent technology/worker
        // receipts remain unchanged; legacy unsequenced weather stays rejected.
        // Revision 20 adds targeted shared quest-record offers and exact
        // applied/stale receipts, using the session-bound event/full sequence.
        // Revision 21 binds all navigation full/event traffic to the current
        // lobby/host/application epoch and physical actor. Bare v2 is rejected.
        // Revision 22 adds the independent checked shared-navigation baseline
        // offer/applied/stale lane. Teleport controls and scripts are not ACKed.
        // Revision 23 binds every craft snapshot, lease and completion to its
        // application epoch and physical actor. Bare v4 craft bodies are rejected.
        // This adds no Craft applied receipt or coordinated loading release.
        // Revision 24 adds host-selected, session-bound mob targets and owner-only
        // native damage. Older peers cannot safely participate in this combat lane.
        // Revision 25 adds epoch-bound fast player visuals with sequenced,
        // definition-only carry state. Older visual payloads are not compatible.
        // Revision 26 binds carried-ground-drop removal to fast visual state,
        // retains drop identity in inventory snapshots, and relays the verified
        // blacksmith tutorial encounter to the authoritative host spawner.
        // Revision 27 makes technology popups presentation-only. Actual reveals
        // use their own commit notification; older peers pre-apply popup state
        // and cannot safely share this confirmation flow.
        // Revision 28 makes client unlock notifications presentation hints,
        // confirmed by canonical snapshots instead of replaying native scripts.
        // Revision 29 adds complete WorldZone collider bits to full navigation
        // snapshots and the shared-navigation baseline's checked projection.
        // Revision 30 makes peer GDZone transitions observation-only. Local
        // native triggers own music; older receivers wrongly start/stop their
        // local audio from another player's transition. Body formats are unchanged.
        // Revision 31 requires session-bound, strictly sequenced clock samples
        // and the same immutable clock body in reliable WakeAll messages.
        // Legacy optional/clockless tails cannot enter the new freshness domain.
        // Revision 32 requires one strict, session-bound movement body for both
        // player position and state, with a shared authenticated actor-incarnation
        // sequence domain so a restarted peer cannot reuse its old wire identity.
        // Legacy optional-tail movement cannot bypass admission or pair callbacks.
        // Revision 33 joins reliable actions and movement in one complete v2
        // snapshot and shared actor-incarnation order. Stable semantic action
        // identities reject regressions/conflicts and preserve active keepalives.
        // Revision 34 adds the host-authoritative campaign identification-colour
        // lane. Older peers cannot claim, assign or display the shared palette, so
        // mixed sessions are rejected before world entry.
        // Revision 35 adds the installed game build to the exact-compatibility
        // identity (lobby data, member data, invite/lobby-info packets and the
        // admission Hello). The mod is compiled against exact game assemblies, so
        // a different game build is rejected like a different product version.
        // Revision 36 adds the host-authoritative session configuration to the
        // same identity. Settings that change shared, persisted or authoritative
        // behaviour, and the load barrier's configuration-gated receiver set, must
        // agree exactly; presentation-only preferences are deliberately excluded.
        // Revision 37 binds drop pickup claims/results/cancellation to a unique
        // attempt. Revision-36 peers cannot parse these frames or safely share
        // the fail-closed arbitration contract.
        // Revision 38 adds the host-authoritative debug kill lane. A member asks
        // the current host to kill a named player, the host authorizes and
        // revalidates the target, and the peer that owns that player applies a
        // native zero-HP death locally. Older peers cannot parse the three frames
        // or share the authorization rule, so mixed sessions are rejected before
        // world entry.
        // Revision 39 requires exact mixed GameRes/parity admission and reduces
        // carried-item presentation to the two-field id/value projection. No
        // outer frame fields are added, but older peers emit full Item JSON and
        // cannot satisfy the stricter admission contract, so reject mixed builds.
        // Revision 40 makes live WGO snapshots host-to-client only and binds
        // each snapshot/transfer envelope and body to the current lobby, host
        // and application epoch. Older peers emit unbound client-authored state.
        // Revision 41 adds an exact-session Ready -> Join Game request/response
        // and a targeted host/newcomer load path for running worlds.
        // Revision 42 adds a targeted, full Inventory v2 receiver baseline with
        // exact applied/stale receipts; periodic inventory broadcasts are not
        // readiness acknowledgements.
        // Revision 43 adds the independent campaign-only player parity baseline
        // lane with targeted applied/stale receipts. Character and runtime
        // presentation remain outside that projection.
        // Revision 44 adds targeted full Craft v4 receiver offers with exact
        // applied/stale receipts. Queue admission is not native installation.
        // Revision 45 adds the typed host-arbitrated Inquisitor campaign
        // body-capacity occurrence lane. It carries a semantic occurrence ID,
        // not a client-authored scalar; 124 and 125 remain reserved.
        // Revision 46 adds host-issued world-generation identity to native
        // world-entry descriptors and wraps world-scoped messages at first
        // transport admission. Checkpoint control remains reserved at 124.
        // Revision 47 adds RNET v3 bounded native fragmentation for complete
        // reliable frames larger than Steam's single-packet limit. Fragment
        // frames are capped at 256 KiB including their fixed header; the
        // reassembled application frame remains bounded at 8 MiB.
        // Revision 48 adds authenticated opcode-124 passive checkpoint transfer
        // before native load activation. It does not activate received typed
        // entries or grant gameplay authority.
        // Revision 49 adds an explicit accepted-attempt/selected-head agreement
        // after passive installation. Agreement remains pre-native preparation
        // custody; it does not activate a received typed entry or release play.
        // Revision 50 adds the opcode-127 native bootstrap enrollment lane:
        // host prepare requests bound to the exact H1 and frozen roster,
        // bounded entrant fresh-profile uploads, and H2 publication notices.
        // A notice is not install, selection, or gameplay authority.
        // Revision 51 changes the client NEW_GAME route: an entrant no longer
        // starts its own native new game. It enrolls, then acquires exactly
        // the announced H2 over the authenticated opcode-124 lane, which the
        // released host serves only to admitted entrants of that attempt.
        // Revision 52 adds the opcode-127 newcomer kinds (prepare, profile,
        // notice and refusal). Before GAME_START, the host of an existing
        // campaign uses them to give never-enrolled lobby members a fresh
        // keeper in the campaign's next revision; each newcomer then checks its
        // own new keeper on received entry. A notice is still not install,
        // selection, or gameplay authority.
        // Revision 53 changes the running-join route: a joiner without a keeper
        // in the host's typed campaign is prepared as a newcomer for exactly
        // its accepted running-join attempt, before any checkpoint offer, and
        // is then served exactly the committed continuation that holds its
        // new keeper.
        // Revision 54 adds the CampaignUnavailable running-join response. A host
        // whose campaign slot has no typed world for the session, as after a
        // new game, refuses a running join at once instead of letting it wait
        // out the source-admission window. Older peers cannot parse the status.
        // Revision 55 correlates the pre-lobby LobbyRequest/LobbyInfo lookup of a
        // Steam Rich Presence join: the request carries a request ID that the
        // host's reply echoes last, and a client starts a join only from the
        // reply to its current lookup, within its deadline. A late reply to a
        // cancelled or superseded lookup, even from the same host, is ignored.
        // Revision 56 adds the fault-injection fingerprint ("test_faults") to the
        // shared-settings identity: the developer fault injector now perturbs
        // live traffic when configured, and every player must run the same
        // fault settings. With no faults configured the fingerprint is "off".
        // Revision 57 adds the opcode-128 native-route health probe: a member
        // whose reliable route fell back to the native path is probed every
        // two seconds with a lobby- and epoch-bound frame, judged silent or lost
        // by its answers and its own probes, and may announce one loading hold
        // before a blocking load. Older peers cannot parse the opcode.
        // Revision 58 adds the sender's transport nonce to the world-generation
        // envelope (version 2): a receiver refuses a world payload of a member's
        // earlier membership, judged by the nonce its transport has bound, the
        // member's lobby member data and the nonces of released incarnations.
        // Older peers cannot parse the envelope.
        // Revision 59 adds the opcode-129 presentation command lane: the
        // initiator of a cutscene sends the commands of a first set of kinds,
        // each a versioned frame bound to the session epoch, to the members of
        // its world, which validate them and keep a checkpoint per sender
        // without applying anything. Older peers cannot parse the opcode.
        // Revision 60 makes the combat death animation (sub-type 7) the
        // sender's claim on one object state: it names the object id beside
        // the unique id, and the sender is the claimant. Two games that bring
        // one object to zero within one network delay settle the tie the same
        // way without a round trip, every other game suppresses its own copy
        // of the zero-health activity, and a late animation naming a different
        // object id is refused. The unique-id/object-id pair cannot distinguish
        // a later same-id state. Older peers read only the unique id and would
        // run the activity again, so mixed sessions are rejected before world
        // entry.
        // Revision 61 is the integrated wire bundle. On existing checkpoint
        // transfer opcode 124, schema 3 freezes the durable-replica ACK context
        // and inner kind 10 reports the container and revision-index digests a
        // receiver re-hashed from its own installed replica; the host binds that
        // evidence to the authenticated sender and frozen roster. Schema 2 is
        // refused. Opcode 132 carries the world-generation-scoped multiplayer
        // save record round, member-owned character uploads, save request/results
        // and thaw. Opcode 133 carries story-item member reports and host records.
        // Revision 61 also includes craft-settlement frames, fishing discovery
        // reports, the installed-checkpoint receipt added to the world-entry
        // Prepared report, and the baseline-convergence confirmation receipt
        // bound to the current summary episode. These layouts form one integrated
        // revision. In SpawnSync's existing canonical-placement tuple, canonical
        // UID 0, an empty object ID and an empty JSON body terminate the exact
        // pending placement request; this semantic extension is part of revision 61.
        // Revision 62 lets the host settle ties on ordinary objects (trees and
        // stones), whose zero-health activity the game runs at once: a local
        // hit that brings one to zero waits as a claim, a client asks the host
        // (combat sub-type 14), the host ranks its own hits and the clients'
        // claims in one round with the shared tie-break and answers each
        // claimant (sub-type 15), and only the winner runs the activity, once.
        // Older peers would run every such tie on both games and cannot parse
        // the sub-types, so mixed sessions are rejected before world entry.
        // Revision 63 makes the host's multiplayer typed-save policy explicit
        // in the save-lane result vocabulary and admits only implementations
        // that can answer opcode 132 with the current round semantics. Older
        // clients cannot answer the host's default-on save asks reliably, so
        // mixed sessions are refused before world entry.
        // Revision 65 adds the authenticated newcomer returning-claim lane on
        // opcode 127: schema 2 carries the optional 105-byte peer claim
        // (NewcomerClaim) and the host's decision plus decided head
        // (NewcomerDecision). Older peers cannot parse the new kinds/schema, so
        // mixed sessions are refused before world entry.
        // Revision 66 is the next revision after 65. Its enrollment profile bodies
        // carry profile format 19 (a payer-credit marker after the format-18 tail),
        // which older peers cannot parse, so mixed sessions are refused before
        // world entry. Format-18 bodies remain readable as retained records.
        // Host-command opcodes 130 (request) and 131 (result) are registered in revision 66.
        // The host receives 130 and answers on 131; a client sends heads queries and takes
        // results, and no play code submits a command yet.
        // The animator-global parity payload is version 6 in revision 66: it carries the pose
        // stamp (pose sequence, owner kind, movement action sequence). Receivers decode it and
        // pass it to the arbiter, which confirms it against the bound sender.
        // The NPC visual frame is version 8 in revision 66: it carries an owner kind after the
        // puppet epoch. Receivers refuse version 7 and any owner kind other than the generic lane.
        // Scene.start:v1 layout 6 names the exact start token when an open scene or object graph
        // ends; protocol revision 67 retains these scene layouts.
        // The scene start (op 70) and scene finish (op 76) frames carry the sender's run number
        // in revision 66: a non-zero u32 after the zone id, and op 70 also a flags byte after it
        // (bit 0 = sent to a late joiner). Receivers refuse the layouts without them, and a finish
        // ends only the retained run that has the same number.
        // Revision 67 carries profile format 20 through the existing checkpoint and
        // enrollment lanes. Revision 68 adds witnessed nested chest deposits as
        // InventorySync v3 subtype 12; revision 69 adds bounded empty-bag acquisition
        // witnesses to personal checkpoint subtype 5 and matching drop confirmations
        // to subtype 6. Older peers cannot prove that custody, so the exact-build
        // lobby gate refuses mixed sessions before world entry. GKCR envelope versions
        // 1-3 and every opcode remain unchanged.
        // Revision 70 assigns deterministic native IDs to legacy shared campaign
        // WGOs before restore registration and reserves that allocator domain.
        public const string Revision = "70";
    }

    public enum WorldEntryBarrierPhase : byte
    {
        Prepare = 0,
        Prepared = 1,
        Release = 2
    }

    public enum IntroSkipPhase : byte
    {
        Request = 0,
        Grant = 1,
        Progress = 2,
        Cancel = 3,
        Release = 4
    }

    public enum TradePhase : byte
    {
        Request = 0,
        Invite = 1,
        Accept = 2,
        Decline = 3,
        Begin = 4,
        Offer = 5,
        Ready = 6,
        Cancel = 7,
        Commit = 8,
        CommitAck = 9,
        // Phase A WP-14: a member's report that a host cancellation has settled on its side (refund placed, or escrow kept
        // with nothing pending). Sent member to host only; it shortens the host's terminal-cancel window.
        CancelSettled = 10
    }

    public sealed class CutsceneCameraState
    {
        public bool FlyBack;
        public long TargetUniqueId;
        public string TargetCustomTag = "";
        public string TargetObjId = "";
        public string TargetName = "";
        public string TargetRelativePath = "";
        public Vector3 TargetPosition;
        public float Duration;
    }

    /// <summary>
    /// Binary message writer with pooled memory stream.
    /// Usage: using (var w = new MsgWriter(Op.Position)) { w.Write(x); ... return w.ToArray(); }
    /// </summary>
    public sealed class MsgWriter : IDisposable
    {
        private readonly MemoryStream _stream;
        private readonly BinaryWriter _writer;
        private bool _disposed;

        public MsgWriter(Op op, int initialCapacity = 256)
        {
            _stream = new MemoryStream(initialCapacity);
            _writer = new BinaryWriter(_stream, Encoding.UTF8);
            _writer.Write((byte)op);
        }

        public void Write(byte v) => _writer.Write(v);
        public void Write(sbyte v) => _writer.Write(v);
        public void Write(short v) => _writer.Write(v);
        public void Write(ushort v) => _writer.Write(v);
        public void Write(int v) => _writer.Write(v);
        public void Write(uint v) => _writer.Write(v);
        public void Write(long v) => _writer.Write(v);
        public void Write(ulong v) => _writer.Write(v);
        public void Write(float v) => _writer.Write(v);
        public void Write(double v) => _writer.Write(v);
        public void Write(bool v) => _writer.Write(v);

        /// <summary>
        /// Write string with length prefix (BinaryWriter's default format)
        /// </summary>
        public void Write(string v) => _writer.Write(v ?? "");

        /// <summary>
        /// Write Vector2 as two floats
        /// </summary>
        public void Write(Vector2 v)
        {
            _writer.Write(v.x);
            _writer.Write(v.y);
        }

        /// <summary>
        /// Write Vector3 as three floats
        /// </summary>
        public void Write(Vector3 v)
        {
            _writer.Write(v.x);
            _writer.Write(v.y);
            _writer.Write(v.z);
        }

        /// <summary>
        /// Write raw bytes without length prefix
        /// </summary>
        public void WriteRaw(byte[] data)
        {
            _writer.Write(data);
        }

        /// <summary>
        /// Write bytes with length prefix
        /// </summary>
        public void WriteBytes(byte[] data)
        {
            _writer.Write(data.Length);
            _writer.Write(data);
        }

        /// <summary>
        /// Write a portion of bytes without length prefix (for chunked transfers)
        /// </summary>
        public void WriteBytes(byte[] data, int offset, int count)
        {
            _writer.Write(data, offset, count);
        }

        /// <summary>
        /// Get the complete message as byte array
        /// </summary>
        public byte[] ToArray()
        {
            _writer.Flush();
            return _stream.ToArray();
        }

        /// <summary>
        /// Current message length
        /// </summary>
        public int Length => (int)_stream.Length;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _writer?.Dispose();
            _stream?.Dispose();
        }
    }

    /// <summary>
    /// Binary message reader. Lightweight struct for reading binary messages.
    /// A frame is peer input, so a length the frame declares is never trusted as an
    /// allocation size: every variable-length read is capped by <see cref="Remaining"/>
    /// before anything is allocated. A declared length therefore costs at most the
    /// bytes the peer actually sent, whichever opcode handler asked for it.
    /// </summary>
    public struct MsgReader
    {
        private readonly BinaryReader _reader;
        private readonly MemoryStream _stream;

        /// <summary>
        /// The opcode of this message
        /// </summary>
        public readonly Op Op;

        /// <summary>
        /// Total length of the message
        /// </summary>
        public readonly int Length;

        public MsgReader(byte[] buffer, int length)
        {
            Length = length;
            _stream = new MemoryStream(buffer, 0, length, writable: false);
            _reader = new BinaryReader(_stream, Encoding.UTF8);
            Op = (Op)_reader.ReadByte();
        }

        public byte ReadByte() => _reader.ReadByte();
        public sbyte ReadSByte() => _reader.ReadSByte();
        public short ReadInt16() => _reader.ReadInt16();
        public ushort ReadUInt16() => _reader.ReadUInt16();
        public int ReadInt32() => _reader.ReadInt32();
        public uint ReadUInt32() => _reader.ReadUInt32();
        public long ReadInt64() => _reader.ReadInt64();
        public ulong ReadUInt64() => _reader.ReadUInt64();
        public float ReadFloat() => _reader.ReadSingle();
        public double ReadDouble() => _reader.ReadDouble();
        public bool ReadBool() => _reader.ReadBoolean();

        /// <summary>
        /// Read a string with BinaryWriter's 7-bit length prefix. The prefix is checked
        /// against the frame first, because the runtime reader may size its builder
        /// from the declared length before it finds the stream too short. A malformed,
        /// negative or overlong prefix throws <see cref="EndOfStreamException"/>, the
        /// exception a truncated string already raised, and leaves nothing to read so
        /// the refused bytes cannot be taken for later fields. A string that fits is
        /// decoded exactly as before.
        /// </summary>
        public string ReadString()
        {
            if (!TryPeekStringByteLength(out int byteLength, out int prefixLength) ||
                byteLength > Remaining - prefixLength)
            {
                _stream.Position = Length;
                throw new EndOfStreamException(
                    "String length prefix is malformed or exceeds the remaining message.");
            }

            return _reader.ReadString();
        }

        public Vector2 ReadVector2() => new Vector2(_reader.ReadSingle(), _reader.ReadSingle());
        public Vector3 ReadVector3() => new Vector3(_reader.ReadSingle(), _reader.ReadSingle(), _reader.ReadSingle());

        /// <summary>
        /// Read raw bytes (fixed length, no prefix). A count beyond the end returns the
        /// bytes that remain, as it always did, so callers that compare the returned
        /// length keep working; only the buffer is now sized from the frame instead of
        /// from the requested count. A negative count still reaches the runtime reader
        /// so its ArgumentOutOfRangeException is unchanged for callers that catch it.
        /// </summary>
        public byte[] ReadRawBytes(int count)
        {
            if (count < 0)
                return _reader.ReadBytes(count);
            return _reader.ReadBytes(Math.Min(count, Remaining));
        }

        /// <summary>
        /// Read bytes with length prefix. The declared length is capped like
        /// <see cref="ReadRawBytes"/>: a short frame yields a short array and a
        /// negative length throws, but neither can reserve more than the frame holds.
        /// </summary>
        public byte[] ReadBytes()
        {
            int length = _reader.ReadInt32();
            return ReadRawBytes(length);
        }

        /// <summary>
        /// Read length-prefixed bytes under a caller-chosen bound without throwing.
        /// Refuses a truncated prefix, a negative length, a length above
        /// <paramref name="maxLength"/> and a length the frame cannot supply (no short
        /// read). On refusal the read position is unchanged and
        /// <paramref name="bytes"/> is null, so a codec can reject the whole frame
        /// before it has changed anything.
        /// </summary>
        public bool TryReadBytes(int maxLength, out byte[] bytes)
        {
            bytes = null;
            if (maxLength < 0 || Remaining < sizeof(int))
                return false;

            long start = _stream.Position;
            int length = _reader.ReadInt32();
            if (length < 0 || length > maxLength || length > Remaining)
            {
                _stream.Position = start;
                return false;
            }

            bytes = _reader.ReadBytes(length);
            return true;
        }

        /// <summary>
        /// Read a 7-bit-prefixed string under a caller-chosen bound without throwing.
        /// The bound is the encoded UTF-8 byte length the prefix declares, which also
        /// bounds the decoded character count. Refuses a malformed or negative prefix,
        /// a length above <paramref name="maxUtf8Bytes"/> and a length the frame cannot
        /// supply. On refusal the read position is unchanged and
        /// <paramref name="value"/> is null.
        /// </summary>
        public bool TryReadString(int maxUtf8Bytes, out string value)
        {
            value = null;
            if (maxUtf8Bytes < 0 ||
                !TryPeekStringByteLength(out int byteLength, out int prefixLength) ||
                byteLength > maxUtf8Bytes ||
                byteLength > Remaining - prefixLength)
                return false;

            value = _reader.ReadString();
            return true;
        }

        /// <summary>
        /// Decode BinaryWriter's 7-bit string length prefix without consuming it. The
        /// public Read7BitEncodedInt is unavailable on the mod's target framework, and
        /// the runtime readers disagree on a bad prefix, so the frame decides here: at
        /// most five bytes, the fifth carrying only the three bits that keep an int32
        /// non-negative, and no prefix running past the end of the message. Anything
        /// else is malformed. Non-minimal encodings the runtime reader accepts are
        /// accepted, because this only guards the read that follows.
        /// </summary>
        private bool TryPeekStringByteLength(out int byteLength, out int prefixLength)
        {
            byteLength = 0;
            prefixLength = 0;
            long start = _stream.Position;
            uint value = 0;
            int consumed = 0;
            bool complete = false;
            for (int shift = 0; shift <= 28 && !complete; shift += 7)
            {
                int next = _stream.ReadByte();
                if (next < 0)
                    break;
                consumed++;
                if (shift == 28 && next > 0x07)
                    break;
                value |= (uint)(next & 0x7F) << shift;
                complete = (next & 0x80) == 0;
            }

            _stream.Position = start;
            if (!complete)
                return false;

            byteLength = (int)value;
            prefixLength = consumed;
            return true;
        }

        /// <summary>
        /// Bytes remaining in the message
        /// </summary>
        public int Remaining => Length - (int)_stream.Position;
    }

    /// <summary>
    /// Extension methods for binary protocol
    /// </summary>
    public static class BinaryProtocolExtensions
    {
        /// <summary>
        /// Check if a byte array is a binary protocol message (vs legacy string message)
        /// Binary messages always start with a valid Op byte (1-255)
        /// Legacy string messages start with ASCII letters
        /// </summary>
        public static bool IsBinaryMessage(byte[] data, int length)
        {
            if (data == null || length < 1) return false;

            byte firstByte = data[0];

            // Check if the first byte matches any known Op enum value.
            // Legacy string messages start with ASCII letters (65-90, 97-122)
            // so we check against all defined opcodes explicitly.
            return System.Enum.IsDefined(typeof(Op), firstByte);
        }
    }
}
