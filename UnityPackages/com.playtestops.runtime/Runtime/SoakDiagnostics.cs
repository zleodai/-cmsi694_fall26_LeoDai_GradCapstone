namespace PlaytestOps.RuntimeStreaming
{
    /// <summary>Cumulative Unity errors, assertions, and exceptions for a launched soak participant.</summary>
    public static class SoakDiagnostics
    {
        internal static RuntimeLogForwarder Source;

        public static void ReadErrors(out int count, out int dropped, out string lastError)
        {
            var source = Source;
            if (source != null)
            {
                source.ReadErrorSummary(out count, out dropped, out lastError);
                return;
            }
            count = dropped = 0;
            lastError = null;
        }
    }
}
