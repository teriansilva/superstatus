namespace SuperStatus.Data.Constants
{
    /// <summary>
    /// #460: the optional <c>status</c> query parameter of the anonymous heartbeat ping
    /// (<c>/heartbeat/{token}?status=degraded</c>). Validated with the same strict allow-list
    /// at BOTH ingress layers (the public Web forward and the internal API sink), before any
    /// write: absent or <c>ok</c> = healthy, <c>degraded</c> = degraded. Anything else —
    /// an empty value, an unknown word, a different case, or the parameter given more than
    /// once — is rejected, so a misconfigured agent records nothing and its check goes down.
    /// </summary>
    public static class HeartbeatPingStatus
    {
        public const string QueryKey = "status";
        public const string Ok = "ok";
        public const string Degraded = "degraded";

        /// <summary>Parses the raw values of the <c>status</c> query parameter (empty array
        /// when absent). Returns false for anything outside the allow-list.</summary>
        public static bool TryParse(string?[] values, out bool degraded)
        {
            degraded = false;
            if (values.Length == 0) return true;
            if (values.Length > 1) return false;
            switch (values[0])
            {
                case Ok: return true;
                case Degraded: degraded = true; return true;
                default: return false;
            }
        }
    }
}
