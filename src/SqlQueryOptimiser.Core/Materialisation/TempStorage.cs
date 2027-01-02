namespace SqlQueryOptimiser.Core.Analysis;

public sealed record TempStorage(long HeapPages, long LeafPages, long BranchPages, int Depth,
    long AllocationPages, double BuildReads, double Writes, double ScanReads, double PeakKb)
{
    public static TempStorage? Estimate(long? rows, int? width, int keyBytes, BlockStrategy type)
    {
        if (type is not (BlockStrategy.Heap or BlockStrategy.Clustered or BlockStrategy.Nonclustered) ||
            width is not > 0 || rows is null or < 0 ||
            BlockEstimates.Pages(rows, width) is not long heap) return null;
        var indexed = type != BlockStrategy.Heap;
        var nonclustered = type == BlockStrategy.Nonclustered;
        if (BlockEstimates.Pages(rows, width + (nonclustered ? 8 : 0)) is not long leaves) return null;
        long level = leaves, branches = 0;
        int depth = indexed && leaves > 0 ? 1 : 0;
        // Six-byte child pointer, record header and slot. A nonclustered index also stores a heap RID.
        var fanout = Math.Max(2, 8096 / (Math.Clamp(keyBytes, 1, 900) + 10 + (nonclustered ? 8 : 0)));
        while (indexed && level > 1)
        {
            level = (level - 1) / fanout + 1;
            branches += level;
            depth++;
        }
        // Estimate one IAM page per allocation unit per 4GB interval, plus index tree pages.
        static long Allocation(long pages) => pages == 0 ? 0 : (pages - 1) / 524288 + 1;
        var allocation = Allocation(heap) + (indexed ? Allocation(leaves + branches) : 0);
        var writes = (double)heap + allocation + (indexed ? leaves + branches : 0);
        var scan = type == BlockStrategy.Clustered ? leaves + Math.Max(0, depth - 1) : heap;
        return new(heap, leaves, branches, depth, allocation, indexed ? heap : 0, writes, scan, writes * 8);
    }
}
