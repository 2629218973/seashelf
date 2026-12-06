using System.Text;

namespace SeaShelf.Games;

internal sealed record SteamKeyValue(string Key, string? Value, IReadOnlyList<SteamKeyValue> Children);

internal sealed class SteamKeyValues(string input)
{
    private int position;

    public IReadOnlyList<SteamKeyValue> Read() => ReadObject(0);

    private List<SteamKeyValue> ReadObject(int depth)
    {
        if (depth > 32)
            throw new FormatException("Steam metadata exceeds its nesting limit.");

        var entries = new List<SteamKeyValue>();
        while (ReadToken() is { } key)
        {
            if (key.Kind == TokenKind.EndObject && depth > 0)
                return entries;

            if (key.Kind != TokenKind.Text || ReadToken() is not { } value || value.Kind == TokenKind.EndObject)
                throw new FormatException("Invalid Steam metadata entry.");

            entries.Add(value.Kind == TokenKind.BeginObject
                ? new SteamKeyValue(key.Text, null, ReadObject(depth + 1))
                : new SteamKeyValue(key.Text, value.Text, []));
        }

        return depth == 0 ? entries : throw new FormatException("Unclosed Steam metadata object.");
    }

    private Token? ReadToken()
    {
        while (position < input.Length)
        {
            if (char.IsWhiteSpace(input[position]))
            {
                position++;
                continue;
            }

            if (input[position] == '/' && position + 1 < input.Length && input[position + 1] == '/')
            {
                position += 2;
                while (position < input.Length && input[position] != '\n')
                    position++;
                continue;
            }

            var start = position++;
            switch (input[start])
            {
                case '{': return new Token(TokenKind.BeginObject, "");
                case '}': return new Token(TokenKind.EndObject, "");
                case '"': return new Token(TokenKind.Text, ReadQuotedText());
                default:
                    while (position < input.Length && !char.IsWhiteSpace(input[position])
                        && input[position] is not ('{' or '}' or '"'))
                        position++;
                    return new Token(TokenKind.Text, input[start..position]);
            }
        }

        return null;
    }

    private string ReadQuotedText()
    {
        var text = new StringBuilder();
        while (position < input.Length)
        {
            var ch = input[position++];
            if (ch == '"')
                return text.ToString();
            if (ch == '\\' && position < input.Length && input[position] is '\\' or '"')
                ch = input[position++];
            text.Append(ch);
        }

        throw new FormatException("Unclosed Steam metadata string.");
    }

    private enum TokenKind { Text, BeginObject, EndObject }
    private sealed record Token(TokenKind Kind, string Text);
}
