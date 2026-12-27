using System;

namespace UnityEngine.TestTools
{
    public struct CoveredSequencePoint
    {
        public System.Reflection.MethodBase? method;
        public uint ilOffset;
        public uint hitCount;
        public string filename;
        public uint line;
        public uint column;
    }

    public static class Coverage
    {
        private static bool s_Enabled;
        public static Action<bool>? SetEnabledAction;
        public static bool enabled
        {
            get => s_Enabled;
            set
            {
                SetEnabledAction?.Invoke(value);
                s_Enabled = value;
            }
        }
        public static Func<System.Reflection.MethodBase, CoveredSequencePoint[]>? GetSequencePointsForFunc;
        public static CoveredSequencePoint[] GetSequencePointsFor(System.Reflection.MethodBase method) =>
            GetSequencePointsForFunc?.Invoke(method) ?? Array.Empty<CoveredSequencePoint>();
        public static void ResetAll() { }
    }
}
