namespace Squid.Core.Services.Authentication.TwoFactor;

internal static class Base32Codec
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return string.Empty;

        var outputLength = (data.Length * 8 + 4) / 5;
        var chars = new char[outputLength];
        var buffer = 0;
        var bitsLeft = 0;
        var index = 0;

        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;

            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                chars[index++] = Alphabet[(buffer >> bitsLeft) & 0x1F];
            }
        }

        if (bitsLeft > 0)
            chars[index++] = Alphabet[(buffer << (5 - bitsLeft)) & 0x1F];

        return new string(chars, 0, index);
    }

    public static bool TryDecode(string input, out byte[] bytes)
    {
        bytes = null;

        if (string.IsNullOrWhiteSpace(input))
            return false;

        var values = new List<int>(input.Length);
        var seenPadding = false;

        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch) || ch == '-')
                continue;

            if (ch == '=')
            {
                seenPadding = true;
                continue;
            }

            if (seenPadding)
                return false;

            var value = ch switch
            {
                >= 'A' and <= 'Z' => ch - 'A',
                >= 'a' and <= 'z' => ch - 'a',
                >= '2' and <= '7' => ch - '2' + 26,
                _ => -1
            };

            if (value < 0)
                return false;

            values.Add(value);
        }

        if (values.Count == 0)
            return false;

        var outputLength = values.Count * 5 / 8;
        if (outputLength == 0)
            return false;

        var output = new byte[outputLength];
        var buffer = 0;
        var bitsLeft = 0;
        var outIndex = 0;

        foreach (var value in values)
        {
            buffer = (buffer << 5) | value;
            bitsLeft += 5;

            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                output[outIndex++] = (byte)((buffer >> bitsLeft) & 0xFF);
            }
        }

        bytes = output;
        return true;
    }
}
