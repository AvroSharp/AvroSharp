using System;
using System.IO;
using System.Text;

namespace AvroSharp.Tool;

/// <summary>
/// Collects lines for the console, which writes each call's text out at once: a line at a time, a file of a million
/// values spends nearly all its time there. What is collected is written on <see cref="Dispose"/>, also after an error.
/// </summary>
internal sealed class LineBuffer(TextWriter output) : IDisposable
{
    private const int Limit = 32 * 1024;

    private readonly StringBuilder _text = new(Limit);

    public void WriteLine(string line)
    {
        _text.Append(line).Append(output.NewLine);
        if (_text.Length >= Limit)
        {
            Flush();
        }
    }

    public void Dispose() => Flush();

    // Cleared first: a write that fails, as to a closed pipe, isn't tried again on Dispose.
    private void Flush()
    {
        var text = _text.ToString();
        _text.Clear();
        output.Write(text);
    }
}
