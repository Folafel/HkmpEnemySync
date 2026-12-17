namespace HkmpEnemySync
{
    internal static class Identifier
    {
        public const string Name = "HKMPEnemySync";
        // Human-readable mod version (Modding API / release tag).
        public const string Version = "0.1.0-alpha";
        // HKMP limits addon version strings to 10 characters, so keep this short and unique.
        public const string AddonVersion = "0.1.0a";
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
