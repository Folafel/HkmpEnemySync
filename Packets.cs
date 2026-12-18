using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;

namespace HkmpEnemySync
{
    /// <summary>
    /// Packets sent by a client to the server.
    /// </summary>
    public enum ServerPacketId : byte
    {
        Hello = 0,
        EntityState = 1,
        HealthUpdate = 2,
        DamageRequest = 3,
        Snapshot = 4,
        RequestSnapshot = 5
    }

    /// <summary>
    /// Packets sent by the server to a client.
    /// </summary>
    public enum ClientPacketId : byte
    {
        Welcome = 0,
        AuthorityUpdate = 1,
        EntityState = 2,
        HealthUpdate = 3,
        DamageRequest = 4,
        Snapshot = 5,
        RequestSnapshot = 6
    }

    internal static class PacketFactory
    {
        public static IPacketData CreateServerBound(ServerPacketId id)
        {
            switch (id)
            {
                case ServerPacketId.Hello:
                    return new HelloPacket();
                case ServerPacketId.EntityState:
                    return new PacketDataCollection<EntityStateData>();
                case ServerPacketId.HealthUpdate:
                    return new PacketDataCollection<HealthUpdateData>();
                case ServerPacketId.DamageRequest:
                    return new PacketDataCollection<DamageRequestData>();
                case ServerPacketId.Snapshot:
                    return new PacketDataCollection<SnapshotData>();
                case ServerPacketId.RequestSnapshot:
                    return new EmptyPacketData();
                default:
                    return null;
            }
        }

        public static IPacketData CreateClientBound(ClientPacketId id)
        {
            switch (id)
            {
                case ClientPacketId.Welcome:
                    return new WelcomePacket();
                case ClientPacketId.AuthorityUpdate:
                    return new AuthorityUpdatePacket();
                case ClientPacketId.EntityState:
                    return new PacketDataCollection<EntityStateData>();
                case ClientPacketId.HealthUpdate:
                    return new PacketDataCollection<HealthUpdateData>();
                case ClientPacketId.DamageRequest:
                    return new PacketDataCollection<DamageRequestData>();
                case ClientPacketId.Snapshot:
                    return new PacketDataCollection<SnapshotData>();
                case ClientPacketId.RequestSnapshot:
                    return new EmptyPacketData();
                default:
                    return null;
            }
        }
    }

    public class HelloPacket : IPacketData
    {
        public byte ProtocolVersion;

        public void WriteData(IPacket packet)
        {
            packet.Write(ProtocolVersion);
        }

        public void ReadData(IPacket packet)
        {
            ProtocolVersion = packet.ReadByte();
        }

        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => true;
    }

    public class WelcomePacket : IPacketData
    {
        public byte ProtocolVersion;
        public ushort PlayerId;

        public void WriteData(IPacket packet)
        {
            packet.Write(ProtocolVersion);
            packet.Write(PlayerId);
        }

        public void ReadData(IPacket packet)
        {
            ProtocolVersion = packet.ReadByte();
            PlayerId = packet.ReadUShort();
        }

        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => true;
    }

    public class AuthorityUpdatePacket : IPacketData
    {
        public string SceneName = "";
        public ushort AuthorityId;

        public void WriteData(IPacket packet)
        {
            packet.Write(SceneName ?? "");
            packet.Write(AuthorityId);
        }

        public void ReadData(IPacket packet)
        {
            SceneName = packet.ReadString(128);
            AuthorityId = packet.ReadUShort();
        }

        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => true;
    }

    public class EmptyPacketData : IPacketData
    {
        public void WriteData(IPacket packet)
        {
        }

        public void ReadData(IPacket packet)
        {
        }

        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => true;
    }

    /// <summary>
    /// Unreliable transform update for one enemy.
    /// </summary>
    public class EntityStateData : IPacketData
    {
        public uint Id;
        public float X;
        public float Y;
        public float Vx;
        public float Vy;
        public float ScaleX;
        public float ScaleY;
        public float Rotation;

        public void WriteData(IPacket packet)
        {
            packet.Write(Id);
            packet.Write(X);
            packet.Write(Y);
            packet.Write(Vx);
            packet.Write(Vy);
            packet.Write(ScaleX);
            packet.Write(ScaleY);
            packet.Write(Rotation);
        }

        public void ReadData(IPacket packet)
        {
            Id = packet.ReadUInt();
            X = packet.ReadFloat();
            Y = packet.ReadFloat();
            Vx = packet.ReadFloat();
            Vy = packet.ReadFloat();
            ScaleX = packet.ReadFloat();
            ScaleY = packet.ReadFloat();
            Rotation = packet.ReadFloat();
        }

        public bool IsReliable => false;
        public bool DropReliableDataIfNewerExists => false;
    }

    /// <summary>
    /// Reliable health / lifecycle update for one enemy.
    /// State is one of EntityStateValue.
    /// </summary>
    public class HealthUpdateData : IPacketData
    {
        public uint Id;
        public int Hp;
        public int MaxHp;
        public byte State;

        public void WriteData(IPacket packet)
        {
            packet.Write(Id);
            packet.Write(Hp);
            packet.Write(MaxHp);
            packet.Write(State);
        }

        public void ReadData(IPacket packet)
        {
            Id = packet.ReadUInt();
            Hp = packet.ReadInt();
            MaxHp = packet.ReadInt();
            State = packet.ReadByte();
        }

        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => true;
    }

    /// <summary>
    /// Damage request sent by a non-authority client and forwarded to the scene authority.
    /// </summary>
    public class DamageRequestData : IPacketData
    {
        public uint Id;
        public int Damage;
        public float Direction;
        public bool IgnoreInvulnerable;
        public ushort RequesterId;

        public void WriteData(IPacket packet)
        {
            packet.Write(Id);
            packet.Write(Damage);
            packet.Write(Direction);
            packet.Write(IgnoreInvulnerable);
            packet.Write(RequesterId);
        }

        public void ReadData(IPacket packet)
        {
            Id = packet.ReadUInt();
            Damage = packet.ReadInt();
            Direction = packet.ReadFloat();
            IgnoreInvulnerable = packet.ReadBool();
            RequesterId = packet.ReadUShort();
        }

        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => true;
    }

    /// <summary>
    /// Full state of one enemy. Used both for full snapshots and as the despawn/death record.
    /// State is one of EntityStateValue.
    /// </summary>
    public class SnapshotData : IPacketData
    {
        public uint Id;
        public string Name = "";
        public string ParentName = "";
        public int Hp;
        public int MaxHp;
        public byte State;
        public float X;
        public float Y;
        public float Vx;
        public float Vy;
        public float ScaleX = 1f;
        public float ScaleY = 1f;
        public float Rotation;

        public void WriteData(IPacket packet)
        {
            packet.Write(Id);
            packet.Write(Name ?? "");
            packet.Write(ParentName ?? "");
            packet.Write(Hp);
            packet.Write(MaxHp);
            packet.Write(State);
            packet.Write(X);
            packet.Write(Y);
            packet.Write(Vx);
            packet.Write(Vy);
            packet.Write(ScaleX);
            packet.Write(ScaleY);
            packet.Write(Rotation);
        }

        public void ReadData(IPacket packet)
        {
            Id = packet.ReadUInt();
            Name = packet.ReadString(128);
            ParentName = packet.ReadString(128);
            Hp = packet.ReadInt();
            MaxHp = packet.ReadInt();
            State = packet.ReadByte();
            X = packet.ReadFloat();
            Y = packet.ReadFloat();
            Vx = packet.ReadFloat();
            Vy = packet.ReadFloat();
            ScaleX = packet.ReadFloat();
            ScaleY = packet.ReadFloat();
            Rotation = packet.ReadFloat();
        }

        public bool IsReliable => true;
        public bool DropReliableDataIfNewerExists => true;
    }
}
