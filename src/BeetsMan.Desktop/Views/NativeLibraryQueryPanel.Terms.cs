using System.Collections.Immutable;
using System.Text;

namespace BeetsMan.Desktop.Views;

internal sealed partial class NativeLibraryQueryPanel
{
    /// <summary>Splits the query editor into native beets terms, keeping quoted field values together.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query leaves fields, exclusions, combinations, ranges and sort to the native parser.</remarks>
    internal static bool TryReadTerms(string text, out ImmutableArray<string> terms)
    {
        var result = ImmutableArray.CreateBuilder<string>();
        var current = new StringBuilder();
        var quote = '\0';
        var started = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\\' && index + 1 < text.Length && quote != '\'' &&
                (text[index + 1] == '"' || quote == '\0' && (text[index + 1] == '\'' || char.IsWhiteSpace(text[index + 1]))))
            {
                current.Append(text[++index]);
                started = true;
            }
            else if (quote != '\0')
            {
                if (character == quote)
                    quote = '\0';
                else
                    current.Append(character);
            }
            else if (character is '"' or '\'')
            {
                quote = character;
                started = true;
            }
            else if (char.IsWhiteSpace(character))
            {
                if (started)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    started = false;
                }
            }
            else
            {
                current.Append(character);
                started = true;
            }
        }

        if (quote != '\0')
        {
            terms = default;
            return false;
        }
        if (started)
            result.Add(current.ToString());
        terms = result.ToImmutable();
        return true;
    }
}
