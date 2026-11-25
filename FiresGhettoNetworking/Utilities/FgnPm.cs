using Unity.Profiling;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.96: named Unity Profiler samples around FGN's hot-path Harmony patch bodies, so a non-deep capture shows which FGN hook a
    /// main-thread stall sits in. Each marker is created on its hook's first call (EBM MeshBaker lesson: a ProfilerMarker built in a
    /// field initializer runs before the Profiler is up).
    /// </summary>
    internal static class FgnPm
    {
        internal static ProfilerMarker.AutoScope Auto(ref ProfilerMarker marker, ref bool ready, string name)
        {
            if (!ready) { marker = new ProfilerMarker(name); ready = true; }
            return marker.Auto();
        }
    }
}
