using System.Text;

namespace SeaShelf.Media;

public interface IMediaTextEncoding
{
    Encoding Detect(ReadOnlySpan<byte> prefix, bool endOfFile);
}

public sealed class MediaTextEncoding : IMediaTextEncoding
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    public Encoding Detect(ReadOnlySpan<byte> prefix, bool endOfFile)
    {
        if (prefix.StartsWith(Encoding.UTF8.Preamble))
            return new UTF8Encoding(true, true);
        if (prefix.StartsWith(Encoding.UTF32.Preamble))
            return new UTF32Encoding(false, true, true);
        if (prefix.StartsWith(new byte[] { 0, 0, 254, 255 }))
            return new UTF32Encoding(true, true, true);
        if (prefix.StartsWith(Encoding.Unicode.Preamble))
            return new UnicodeEncoding(false, true, true);
        if (prefix.StartsWith(Encoding.BigEndianUnicode.Preamble))
            return new UnicodeEncoding(true, true, true);

        try
        {
            Utf8.GetDecoder().GetCharCount(prefix, endOfFile);
            return Utf8;
        }
        catch (DecoderFallbackException)
        {
            return Gbk;
        }
    }
}
