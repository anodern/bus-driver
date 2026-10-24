using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Allocation-free introsorts used by the tick hot path.
///
/// <c>Array.Sort(T[], int, int, IComparer&lt;T&gt;)</c> binds <c>IComparer&lt;T&gt;.Compare</c> to a new
/// <see cref="Comparison{T}"/> delegate on every call, so a per-lane sort allocates 64 B per lane per tick.
/// That is invisible in a wall-clock profile but shows up as steady-state garbage in the parallel
/// benchmark (Ring(60) measured 7680 B/tick = 120 sorts x 64 B). These hand-written sorts touch no heap.
/// Ties are always broken by a second key so the order is deterministic regardless of the sort strategy.
/// </summary>
internal static class TrafficSort {
    private const int InsertionCutoff = 16;
    private const int DepthLimit = 2 * 32;

    /// <summary>Occupancy order: front ascending, then tail ascending, then id ascending.</summary>
    public static void SortByFrontThenTailThenId(
        int[] keys, int start, int count, float[] front, float[] tail, int[] id) {
        if (count <= 1) {
            return;
        }
        IntroSort(keys, start, start + count, DepthLimit, front, tail, id, ascending: true);
    }

    /// <summary>Commit order: candidate front descending, then id ascending.</summary>
    public static void SortByFrontDescThenId(int[] keys, int start, int count, float[] front, int[] id) {
        if (count <= 1) {
            return;
        }
        IntroSort(keys, start, start + count, DepthLimit, front, null, id, ascending: false);
    }

    private static int Compare(int a, int b, float[] front, float[]? tail, int[] id, bool ascending) {
        float fa = front[a];
        float fb = front[b];
        if (fa < fb) {
            return ascending ? -1 : 1;
        }
        if (fa > fb) {
            return ascending ? 1 : -1;
        }
        if (tail is not null) {
            float ta = tail[a];
            float tb = tail[b];
            if (ta < tb) {
                return -1;
            }
            if (ta > tb) {
                return 1;
            }
        }
        int ia = id[a];
        int ib = id[b];
        return ia < ib ? -1 : ia > ib ? 1 : 0;
    }

    private static void Swap(int[] keys, int i, int j) {
        (keys[i], keys[j]) = (keys[j], keys[i]);
    }

    private static void IntroSort(
        int[] keys, int lo, int hi, int depth, float[] front, float[]? tail, int[] id, bool ascending) {
        while (hi - lo > InsertionCutoff) {
            if (depth-- <= 0) {
                HeapSort(keys, lo, hi, front, tail, id, ascending);
                return;
            }
            int mid = lo + ((hi - lo) >> 1);
            int last = hi - 1;
            if (Compare(keys[mid], keys[lo], front, tail, id, ascending) < 0) {
                Swap(keys, mid, lo);
            }
            if (Compare(keys[last], keys[lo], front, tail, id, ascending) < 0) {
                Swap(keys, last, lo);
            }
            if (Compare(keys[last], keys[mid], front, tail, id, ascending) < 0) {
                Swap(keys, last, mid);
            }
            int pivot = keys[mid];
            int i = lo;
            int j = last;
            while (i <= j) {
                while (Compare(keys[i], pivot, front, tail, id, ascending) < 0) {
                    i++;
                }
                while (Compare(keys[j], pivot, front, tail, id, ascending) > 0) {
                    j--;
                }
                if (i <= j) {
                    Swap(keys, i, j);
                    i++;
                    j--;
                }
            }
            // Recurse into the smaller partition, loop on the larger one: O(log n) stack depth.
            if (j - lo < hi - i) {
                IntroSort(keys, lo, j + 1, depth, front, tail, id, ascending);
                lo = i;
            } else {
                IntroSort(keys, i, hi, depth, front, tail, id, ascending);
                hi = j + 1;
            }
        }
        InsertionSort(keys, lo, hi, front, tail, id, ascending);
    }

    private static void InsertionSort(
        int[] keys, int lo, int hi, float[] front, float[]? tail, int[] id, bool ascending) {
        for (int i = lo + 1; i < hi; i++) {
            int key = keys[i];
            int j = i - 1;
            while (j >= lo && Compare(keys[j], key, front, tail, id, ascending) > 0) {
                keys[j + 1] = keys[j];
                j--;
            }
            keys[j + 1] = key;
        }
    }

    private static void HeapSort(
        int[] keys, int lo, int hi, float[] front, float[]? tail, int[] id, bool ascending) {
        int count = hi - lo;
        for (int i = (count >> 1) - 1; i >= 0; i--) {
            SiftDown(keys, lo, i, count, front, tail, id, ascending);
        }
        for (int end = count - 1; end > 0; end--) {
            Swap(keys, lo, lo + end);
            SiftDown(keys, lo, 0, end, front, tail, id, ascending);
        }
    }

    private static void SiftDown(
        int[] keys, int lo, int root, int count, float[] front, float[]? tail, int[] id, bool ascending) {
        int half = count >> 1;
        while (root < half) {
            int child = (root << 1) + 1;
            int right = child + 1;
            if (right < count && Compare(keys[lo + child], keys[lo + right], front, tail, id, ascending) < 0) {
                child = right;
            }
            if (Compare(keys[lo + root], keys[lo + child], front, tail, id, ascending) >= 0) {
                return;
            }
            Swap(keys, lo + root, lo + child);
            root = child;
        }
    }
}
