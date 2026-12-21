using System;
using System.Text;

namespace UnityLeanMcp.Mcp;

/// <summary>
/// Appends output in one pass while reserving space for a deterministic aggregate marker.
/// </summary>
internal sealed class BoundedTextBuilder
{
    private readonly StringBuilder _builder;
    private readonly int _maxCharacters;
    private readonly int _maxBytes;
    private readonly string _aggregateMarker;
    private int _utf8ByteLength;
    private bool _truncated;

    public BoundedTextBuilder(int maxCharacters, string aggregateMarker)
        : this(maxCharacters, McpOutputLimits.MaxFormattedOutputBytes, aggregateMarker)
    {
    }

    internal BoundedTextBuilder(int maxCharacters, int maxBytes, string aggregateMarker)
    {
        if (maxCharacters < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        }

        if (maxBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        _builder = new StringBuilder(Math.Min(maxCharacters, 4096));
        _maxCharacters = maxCharacters;
        _maxBytes = maxBytes;
        _aggregateMarker = aggregateMarker ?? string.Empty;
    }

    public void Append(string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            AppendCore(value, 0, value.Length);
        }
    }

    public void AppendLine(string? value = null)
    {
        Append(value);
        Append(Environment.NewLine);
    }

    public void AppendBounded(string? value, int maxCharacters, string marker)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (maxCharacters < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        }

        if (value.Length <= maxCharacters)
        {
            Append(value);
            return;
        }

        AppendTruncatedWithMarker(value, maxCharacters, marker);
    }

    public void AppendTrimmedBounded(string? value, int maxCharacters, string marker)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (maxCharacters < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        }

        int length = value.Length;
        while (length > 0 && char.IsWhiteSpace(value[length - 1]))
        {
            length--;
        }

        if (length == 0)
        {
            return;
        }

        if (length <= maxCharacters)
        {
            AppendCore(value, 0, length);
            return;
        }

        AppendTruncatedWithMarker(value, maxCharacters, marker);
    }

    private void AppendTruncatedWithMarker(string value, int maxCharacters, string marker)
    {
        if (marker.Length >= maxCharacters)
        {
            AppendCore(marker, 0, McpOutputLimits.GetSafePrefixLength(marker, maxCharacters));
            return;
        }

        int prefixLength = McpOutputLimits.GetSafePrefixLength(value, maxCharacters - marker.Length);
        AppendCore(value, 0, prefixLength);
        AppendCore(marker, 0, marker.Length);
    }

    public override string ToString() => _builder.ToString();

    public int Length => _builder.Length;

    public bool IsTruncated => _truncated;

    internal int Utf8ByteLength => _utf8ByteLength;

    private void AppendCore(string value, int startIndex, int count)
    {
        if (_truncated || count <= 0)
        {
            return;
        }

        int remainingCharacters = _maxCharacters - _builder.Length;
        int remainingBytes = _maxBytes - _utf8ByteLength;
        if (remainingCharacters <= 0 || remainingBytes <= 0)
        {
            AppendAggregateMarker();
            return;
        }

        int prefixLength = GetFittingPrefixLength(
            value,
            startIndex,
            count,
            remainingCharacters,
            remainingBytes,
            out int prefixBytes);

        if (prefixLength == count)
        {
            AppendRange(value, startIndex, prefixLength, prefixBytes);
            return;
        }

        if (prefixLength > 0)
        {
            AppendRange(value, startIndex, prefixLength, prefixBytes);
        }

        AppendAggregateMarker();
    }

    private void AppendRange(string value, int startIndex, int count, int byteCount)
    {
        _builder.Append(value, startIndex, count);
        _utf8ByteLength += byteCount;
    }

    private void AppendAggregateMarker()
    {
        if (_truncated || string.IsNullOrEmpty(_aggregateMarker))
        {
            _truncated = true;
            return;
        }

        int markerLength = GetFittingPrefixLength(
            _aggregateMarker,
            0,
            _aggregateMarker.Length,
            _maxCharacters,
            _maxBytes,
            out int markerBytes);
        if (markerLength <= 0)
        {
            _truncated = true;
            return;
        }

        while (_builder.Length + markerLength > _maxCharacters ||
               _utf8ByteLength + markerBytes > _maxBytes)
        {
            if (!RemoveLastTextElement())
            {
                break;
            }
        }

        int availableCharacters = _maxCharacters - _builder.Length;
        int availableBytes = _maxBytes - _utf8ByteLength;
        if (availableCharacters >= markerLength && availableBytes >= markerBytes)
        {
            AppendRange(_aggregateMarker, 0, markerLength, markerBytes);
        }

        _truncated = true;
    }

    private bool RemoveLastTextElement()
    {
        int length = _builder.Length;
        if (length == 0)
        {
            return false;
        }

        int removeLength = 1;
        int byteCount;
        if (length >= 2 &&
            char.IsLowSurrogate(_builder[length - 1]) &&
            char.IsHighSurrogate(_builder[length - 2]))
        {
            removeLength = 2;
            byteCount = 4;
        }
        else
        {
            byteCount = GetUtf8ByteCount(_builder[length - 1], null, out _);
        }

        _builder.Remove(length - removeLength, removeLength);
        _utf8ByteLength -= byteCount;
        return true;
    }

    private static int GetFittingPrefixLength(
        string value,
        int startIndex,
        int count,
        int maxCharacters,
        int maxBytes,
        out int byteCount)
    {
        int endIndex = startIndex + count;
        int index = startIndex;
        int characters = 0;
        byteCount = 0;

        while (index < endIndex)
        {
            int elementLength = char.IsHighSurrogate(value[index]) &&
                                index + 1 < endIndex &&
                                char.IsLowSurrogate(value[index + 1])
                ? 2
                : 1;

            if (characters + elementLength > maxCharacters)
            {
                break;
            }

            int elementBytes = GetUtf8ByteCount(
                value[index],
                index + 1 < endIndex ? value[index + 1] : null,
                out _);
            if (byteCount + elementBytes > maxBytes)
            {
                break;
            }

            characters += elementLength;
            byteCount += elementBytes;
            index += elementLength;
        }

        return characters;
    }

    private static int GetUtf8ByteCount(char value, char? nextValue, out bool consumedPair)
    {
        if (char.IsHighSurrogate(value) && nextValue.HasValue && char.IsLowSurrogate(nextValue.Value))
        {
            consumedPair = true;
            return 4;
        }

        consumedPair = false;
        if (value <= 0x7F)
        {
            return 1;
        }

        if (value <= 0x7FF)
        {
            return 2;
        }

        return 3;
    }
}
