#nullable disable
#pragma warning disable CS0618

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;

namespace UnityLeanMcp
{
    /// <summary>
    /// Built-in, token-bounded scene and object introspection helpers for UnityLeanMcp.
    /// Callable directly within unity_eval to inspect scene hierarchy, GameObject components,
    /// project assets, and active selection without context bloat or reflection boilerplate.
    /// </summary>
    public static partial class Inspect
    {
        public const int DefaultMaxDepth = UnityResultFormatter.DefaultMaxDepth;
        public const int DefaultMaxItems = UnityResultFormatter.DefaultMaxItems;
        public const int DefaultMaxOutputCharacters = UnityResultFormatter.DefaultMaxOutputCharacters;

        internal const string CycleTruncationMarker = UnityResultFormatter.CycleTruncationMarker;
        internal const string DepthTruncationMarker = UnityResultFormatter.DepthTruncationMarker;
        internal const string ItemTruncationMarker = UnityResultFormatter.ItemTruncationMarker;
        internal const string OutputTruncationMarker = UnityResultFormatter.OutputTruncationMarker;

        #region Shared Formatting & Guardrail Helpers

        internal static string LimitOutput(
            string value,
            int maxCharacters = DefaultMaxOutputCharacters)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value ?? string.Empty;
            }

            return UnityResultFormatter.LimitOutput(value, maxCharacters);
        }

        private static CancellationToken CreateEffectiveOperationToken(
            CancellationToken callerToken,
            out CancellationTokenSource linkedCts)
        {
            CancellationToken activeToken = OperationExecutionEngine.GetActiveOperationToken();
            if (callerToken.CanBeCanceled && activeToken.CanBeCanceled && callerToken != activeToken)
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, activeToken);
                return linkedCts.Token;
            }

            linkedCts = null;
            return callerToken.CanBeCanceled ? callerToken : activeToken;
        }

        private static PropertyInfo GetCachedProperty(
            Dictionary<Type, PropertyInfo> cache,
            Type type,
            string propertyName,
            Type expectedPropertyType)
        {
            if (type == null) return null;

            lock (cache)
            {
                if (cache.TryGetValue(type, out var cached))
                {
                    return cached;
                }
            }

            PropertyInfo resolved = null;
            try
            {
                var prop = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.PropertyType == expectedPropertyType)
                {
                    resolved = prop;
                }
            }
            catch { }

            lock (cache)
            {
                cache[type] = resolved;
            }

            return resolved;
        }

        internal static string NormalizeProjectRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string clean = path.Trim().Replace('\\', '/');
            while (clean.Length > 1)
            {
                if (clean.StartsWith("./", StringComparison.Ordinal))
                {
                    clean = clean.Substring(2);
                }
                else if (clean[0] == '/')
                {
                    clean = clean.TrimStart('/');
                    if (clean.Length == 0)
                    {
                        return "/";
                    }
                }
                else
                {
                    break;
                }
            }

            while (clean.Length > 1 && clean[clean.Length - 1] == '/')
            {
                clean = clean.Substring(0, clean.Length - 1);
            }

            return clean;
        }

        internal static string TruncateSingleLine(
            string text,
            int maxLength,
            string newlineReplacement = "\\n",
            string crReplacement = "")
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string singleLine = text.Replace("\r", crReplacement).Replace("\n", newlineReplacement);
            if (singleLine.Length > maxLength)
            {
                int prefixLength = Math.Max(0, maxLength);
                if (prefixLength > 0 && char.IsHighSurrogate(singleLine[prefixLength - 1]))
                {
                    prefixLength--;
                }

                return singleLine.Substring(0, prefixLength) + "...";
            }

            return singleLine;
        }

        private static string FormatTextSummary(string text, int maxLength = 30)
        {
            return TruncateSingleLine(text, maxLength);
        }

        private static string FormatComponentList(Component[] comps, string emptyFallback = "No Components")
        {
            if (comps == null || comps.Length == 0)
            {
                return emptyFallback;
            }

            var compNames = new List<string>(comps.Length);
            for (int c = 0; c < comps.Length; c++)
            {
                var comp = comps[c];
                if (comp == null)
                {
                    compNames.Add("Missing Script");
                }
                else
                {
                    try { compNames.Add(comp.GetType().Name); }
                    catch { compNames.Add("Unknown Component"); }
                }
            }

            return compNames.Count > 0 ? string.Join(", ", compNames) : emptyFallback;
        }

        private static string GetHierarchyPath(Transform t)
        {
            if (t == null) return "";
            var segments = new List<string>();
            var visited = new HashSet<Transform>(ReferenceIdentityComparer<Transform>.Instance);
            var cur = t;
            while (cur != null && visited.Add(cur))
            {
                string segName = "Unnamed";
                try { segName = cur.name; } catch { }
                segments.Add(segName);
                Transform p = null;
                try { p = cur.parent; } catch { }
                cur = p;
            }
            segments.Reverse();
            return "/" + string.Join("/", segments);
        }

        internal static readonly TimeSpan DefaultWildcardRegexTimeout = TimeSpan.FromSeconds(1);

        internal static Regex BuildWildcardRegex(string pattern, RegexOptions extraOptions = RegexOptions.None)
        {
            if (string.IsNullOrEmpty(pattern) || (!pattern.Contains('*') && !pattern.Contains('?')))
            {
                return null;
            }

            string regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return new Regex(
                regexPattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | extraOptions,
                DefaultWildcardRegexTimeout);
        }

        private static bool MatchesWildcardOrSubstring(string candidate, string pattern, Regex wildcardRegex)
        {
            if (string.IsNullOrEmpty(pattern) || pattern == "*") return true;
            if (string.IsNullOrEmpty(candidate)) return false;
            if (wildcardRegex == null)
            {
                return candidate.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            try
            {
                return wildcardRegex.IsMatch(candidate);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        private static void ClampHierarchyLimits(ref int maxDepth, ref int maxItems)
        {
            maxDepth = Math.Max(0, Math.Min(maxDepth, 1000));
            maxItems = Math.Max(1, maxItems);
        }

        private static void AppendItemLimitMarkerOnce(StringBuilder sb, string indent, ref bool itemLimitReached)
        {
            if (!itemLimitReached)
            {
                itemLimitReached = true;
                sb.AppendLine($"{indent}{ItemTruncationMarker}");
            }
        }

        private static string FormatRectTransformSummary(RectTransform rt)
        {
            string anchoredPos = rt.anchoredPosition.ToString("F2", CultureInfo.InvariantCulture);
            string sizeDelta = rt.sizeDelta.ToString("F2", CultureInfo.InvariantCulture);
            string rectW = rt.rect.width.ToString("F2", CultureInfo.InvariantCulture);
            string rectH = rt.rect.height.ToString("F2", CultureInfo.InvariantCulture);
            string anchorMin = rt.anchorMin.ToString("F2", CultureInfo.InvariantCulture);
            string anchorMax = rt.anchorMax.ToString("F2", CultureInfo.InvariantCulture);
            string pivot = rt.pivot.ToString("F2", CultureInfo.InvariantCulture);
            return $"RectTransform: anchoredPos={anchoredPos}, sizeDelta={sizeDelta}, rect=({rectW}x{rectH}), anchors=[{anchorMin} to {anchorMax}], pivot={pivot}";
        }

        private static T SafeGet<T>(Func<T> getter, T fallback = default)
        {
            try
            {
                return getter();
            }
            catch
            {
                return fallback;
            }
        }

        private static void ReadGameObjectSummary(
            GameObject go,
            out string name,
            out bool activeSelf,
            out bool activeInHierarchy,
            out string tag,
            out int layer,
            out string layerName)
        {
            name = SafeGet(() => go.name, "Unnamed");
            activeSelf = SafeGet(() => go.activeSelf);
            activeInHierarchy = SafeGet(() => go.activeInHierarchy);
            tag = SafeGet(() => go.tag, "Untagged");
            layer = SafeGet(() => go.layer);
            int resolvedLayer = layer;
            layerName = SafeGet(() => LayerMask.LayerToName(resolvedLayer), string.Empty);
        }

        #endregion
    }
}
