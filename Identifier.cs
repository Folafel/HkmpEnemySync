namespace HkmpEnemySync
{
    internal static class Identifier
    {
        public const string Name = "EnemySync";
        public const string Version = "1.1.0";
    }

    internal static class Protocol
    {
        public const byte Version = 1;
    }

    internal static class EntityStateValue
    {
        public const byte Alive = 0;
        public const byte Dead = 1;
        public const byte Despawned = 2;
    }
}
