namespace ArcFlow.Core.Util
{
    /// <summary>SmartZip 4.16 Util.ahk CacheEncode/CacheDecode 的迁移。</summary>
    public static class CacheCodec
    {
        public static string Encode(string value)
        {
            value = value ?? "";
            return value.Replace("%", "%25").Replace("\t", "%09").Replace("\r", "%0D").Replace("\n", "%0A");
        }

        public static string Decode(string value)
        {
            value = value ?? "";
            return value.Replace("%0A", "\n").Replace("%0D", "\r").Replace("%09", "\t").Replace("%25", "%");
        }
    }
}
