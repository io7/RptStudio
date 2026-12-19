using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed partial class RptParser
{
    // Both the main and embedded section readers call TslvReader.ReadAll in this
    // partial class. The native editor uses Chunks.TslvReader directly and keeps
    // the map, its title and its position in the original drawing order.
    private static class TslvReader
    {
        public static List<TslvRecord> ReadAll(byte[] stream)
        {
            var records = Chunks.TslvReader.ReadAll(stream);
            // The section reader has no map object. Its unknown-object fallback
            // treats the closing 183 as an opener and skips every following
            // control while looking for 184. Omit only complete map placements.
            int map = -1, kept = 0;
            bool inSection = false;
            for (int i = 0; i < records.Count; i++)
            {
                int tag = records[i].Tag;
                if (TslvRecord.IsSectionStart(tag))
                {
                    map = -1;
                    inSection = true;
                }
                if (TslvRecord.IsSectionEnd(tag)) inSection = false;
                if (tag == 183 && map >= 0)
                {
                    kept = map;
                    map = -1;
                    continue;
                }
                if (!inSection || tag is >= 159 and <= 186)
                    map = inSection && tag == 182 ? kept : -1;
                if (kept != i) records[kept] = records[i];
                kept++;
            }
            if (kept < records.Count) records.RemoveRange(kept, records.Count - kept);
            return records;
        }
    }
}
