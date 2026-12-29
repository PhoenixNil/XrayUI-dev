namespace XrayUI.Services
{
    public static class LogLineParser
    {
        /// <summary>
        /// Length of the leading "yyyy/MM/dd HH:mm:ss[.ffffff]" timestamp on a raw xray log line, or 0
        /// without one. The log window dims that prefix.
        /// </summary>
        public static int TimestampLength(string line)
        {
            if (line.Length < 19 ||
                !char.IsAsciiDigit(line[0]) ||
                line[4] != '/' || line[7] != '/' || line[10] != ' ' ||
                line[13] != ':' || line[16] != ':')
            {
                return 0;
            }

            var timeEnd = line.IndexOf(' ', 11);
            return timeEnd < 0 ? line.Length : timeEnd;
        }
    }
}
