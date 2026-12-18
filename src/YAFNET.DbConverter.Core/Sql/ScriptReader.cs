// Copyright (c) 2026 Ingo Herbote - https://www.yetanotherforum.net/
// Licensed under the Apache License, Version 2.0. See LICENSE.md in the project root.

namespace YAF.DbConverter.Sql;

using System.IO.Compression;
using System.Text;
using System.Text.Unicode;

/// <summary>
/// Splits a script, such as the ones of pg_dump and mysqldump, into its statements.
/// It works with bytes, as scripts for MySQL can contain binary data.
/// </summary>
internal sealed class ScriptReader : IDisposable
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private readonly bool isMySql;

    private readonly Stream stream;

    private readonly byte[] buffer = new byte[1 << 16];

    private readonly MemoryStream text = new();

    private byte[] delimiter = [.. ";"u8];

    private int position;

    private int count;

    public ScriptReader(string path, bool isMySql)
    {
        this.isMySql = isMySql;

        Stream file = File.OpenRead(path);
        var isCompressed = file.ReadByte() == 0x1F && file.ReadByte() == 0x8B;
        file.Position = 0;
        this.stream = isCompressed ? new GZipStream(file, CompressionMode.Decompress) : file;

        if (this.Continues([0xFF, 0xFE]) || this.Continues([0xFE, 0xFF]))
        {
            this.Dispose();
            throw new ConversionException(
                "The script is encoded as UTF-16. This happens if it was created with > in PowerShell, which can damage the data. Create it again, with the option --result-file of mysqldump or --file of pg_dump.");
        }

        if (this.Continues([0xEF, 0xBB, 0xBF]))
        {
            this.Skip(3);
        }
    }

    /// <summary>
    /// Gets a value indicating whether the rest of the file starts with these bytes.
    /// </summary>
    public bool Continues(ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (this.Peek(i) != bytes[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads the next statement without its end and without comments, null if there is none.
    /// Commands for psql are returned too, they start with a backslash.
    /// </summary>
    public string? ReadStatement()
    {
        this.text.SetLength(0);
        while (this.Peek() is var next and >= 0)
        {
            if (this.text.Length == 0)
            {
                if (next <= ' ')
                {
                    this.Skip(1);
                    continue;
                }

                if (next == '\\' && !this.isMySql)
                {
                    return this.ReadLine();
                }

                if (this.isMySql && this.ContinuesWithDelimiterCommand())
                {
                    this.ReadDelimiter();
                    continue;
                }
            }

            if (this.Continues(this.delimiter))
            {
                this.Skip(this.delimiter.Length);
                if (this.text.Length > 0)
                {
                    break;
                }
            }
            else if (!this.SkipComment())
            {
                this.ReadPart((byte)next);
            }
        }

        return this.text.Length > 0 ? Decode(this.GetText()) : null;
    }

    /// <summary>
    /// Reads the rows after a COPY statement, without line breaks.
    /// </summary>
    public IEnumerable<string> ReadCopyRows()
    {
        // The rest of the line with the statement.
        this.ReadLine();
        while (this.ReadLine() is { } line)
        {
            if (line == "\\.")
            {
                yield break;
            }

            yield return line;
        }

        throw CreateIncompleteException();
    }

    public void Dispose()
    {
        this.stream.Dispose();
    }

    private static bool IsNameCharacter(int c) =>
        c is '_' or '$' or >= 0x80 || (c >= 0 && char.IsAsciiLetterOrDigit((char)c));

    private static ConversionException CreateIncompleteException() =>
        new("The script is incomplete, its end is missing.");

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new ConversionException(
                "The script is not encoded as UTF-8. Create it again, with the option --default-character-set=utf8mb4 of mysqldump or --encoding=UTF8 of pg_dump.",
                ex);
        }
    }

    private Span<byte> GetText(int start = 0) => this.text.GetBuffer().AsSpan(start, (int)this.text.Length - start);

    /// <summary>
    /// Reads a text or name in quotes, or a single character.
    /// </summary>
    private void ReadPart(byte next)
    {
        var start = (int)this.text.Length;
        switch (next)
        {
            case (byte)'\'' or (byte)'"' when this.isMySql:
                this.ReadQuoted(next, true);
                this.ReplaceBinaryText(start);
                break;
            case (byte)'`' when this.isMySql:
            case (byte)'"':
                this.ReadQuoted(next, false);
                break;
            case (byte)'\'':
                // Only texts like E'...' have escapes in PostgreSQL.
                this.ReadQuoted(next, this.GetLast(1) is 'E' or 'e' && !IsNameCharacter(this.GetLast(2)));
                break;
            case (byte)'$' when !this.isMySql && !IsNameCharacter(this.GetLast(1)) && this.ReadDollarTag() is { } tag:
                this.ReadUntil(tag);
                break;
            default:
                this.Copy();
                break;
        }
    }

    private void ReadQuoted(byte quote, bool hasEscapes)
    {
        this.Copy();
        while (true)
        {
            var c = this.Copy();
            if (c == '\\' && hasEscapes)
            {
                this.Copy();
            }
            else if (c == quote)
            {
                if (this.Peek() != quote)
                {
                    return;
                }

                this.Copy();
            }
        }
    }

    /// <summary>
    /// Writes binary data of mysqldump as hexadecimal number, because it can't be decoded as text.
    /// </summary>
    private void ReplaceBinaryText(int start)
    {
        var quoted = this.GetText(start);
        if (Utf8.IsValid(quoted))
        {
            return;
        }

        var content = quoted[1..^1];
        var bytes = new List<byte>(content.Length);
        var i = 0;
        while (i < content.Length)
        {
            var c = content[i++];
            if (c == '\\')
            {
                c = content[i++] switch
                {
                    (byte)'0' => 0,
                    (byte)'b' => (byte)'\b',
                    (byte)'n' => (byte)'\n',
                    (byte)'r' => (byte)'\r',
                    (byte)'t' => (byte)'\t',
                    (byte)'Z' => 0x1A,
                    var other => other
                };
            }
            else if (c == quoted[0])
            {
                // A quote is written twice.
                i++;
            }

            bytes.Add(c);
        }

        this.text.SetLength(start);
        this.text.Write(Encoding.ASCII.GetBytes($"x'{Convert.ToHexString(bytes.ToArray())}'"));
    }

    /// <summary>
    /// Reads the start of a text like $name$...$name$, null if it is something else.
    /// </summary>
    private byte[]? ReadDollarTag()
    {
        var length = 1;
        for (var c = this.Peek(length); c != '$'; c = this.Peek(length))
        {
            if (!IsNameCharacter(c) || length > 100 || (length == 1 && char.IsAsciiDigit((char)c)))
            {
                return null;
            }

            length++;
        }

        var tag = this.buffer.AsSpan(this.position, length + 1).ToArray();
        this.text.Write(tag);
        this.Skip(tag.Length);
        return tag;
    }

    private void ReadUntil(byte[] end)
    {
        while (!this.Continues(end))
        {
            this.Copy();
        }

        this.text.Write(end);
        this.Skip(end.Length);
    }

    private bool SkipComment()
    {
        if ((this.Continues("--"u8) && (!this.isMySql || this.Peek(2) <= ' ')) || (this.isMySql && this.Peek() == '#'))
        {
            while (this.Peek() is >= 0 and not '\n')
            {
                this.Skip(1);
            }

            return true;
        }

        // Comments like /*!40101 ... */ are statements for some versions of MySQL.
        if (!this.Continues("/*"u8) || (this.isMySql && (this.Continues("/*!"u8) || this.Continues("/*M!"u8))))
        {
            return false;
        }

        var depth = 0;
        do
        {
            if (this.Peek() < 0)
            {
                throw CreateIncompleteException();
            }

            // Only PostgreSQL allows comments in comments.
            var change = 0;
            if (this.Continues("*/"u8))
            {
                change = -1;
            }
            else if (this.Continues("/*"u8) && (depth == 0 || !this.isMySql))
            {
                change = 1;
            }

            depth += change;
            this.Skip(change == 0 ? 1 : 2);
        }
        while (depth > 0);

        if (this.text.Length > 0)
        {
            this.text.WriteByte((byte)' ');
        }

        return true;
    }

    private bool ContinuesWithDelimiterCommand()
    {
        var command = "DELIMITER "u8;
        for (var i = 0; i < command.Length; i++)
        {
            var c = this.Peek(i);
            if (c < 0 || char.ToUpperInvariant((char)c) != command[i])
            {
                return false;
            }
        }

        return true;
    }

    private void ReadDelimiter()
    {
        var name = this.ReadLine()!["DELIMITER ".Length..].Trim();
        if (name.Length > 0)
        {
            this.delimiter = StrictUtf8.GetBytes(name);
        }
    }

    /// <summary>
    /// Reads the rest of the line without the line break, null at the end of the file.
    /// </summary>
    private string? ReadLine()
    {
        if (this.Peek() < 0)
        {
            return null;
        }

        this.text.SetLength(0);
        while (this.Peek() >= 0)
        {
            var rest = this.buffer.AsSpan(this.position, this.count - this.position);
            var end = rest.IndexOf((byte)'\n');
            this.text.Write(end < 0 ? rest : rest[..end]);
            this.Skip(end < 0 ? rest.Length : end + 1);
            if (end >= 0)
            {
                break;
            }
        }

        // In rows this character is always escaped, so here it belongs to the line break.
        var line = Decode(this.GetText().TrimEnd((byte)'\r'));
        this.text.SetLength(0);
        return line;
    }

    /// <summary>
    /// Copies the next byte to the statement.
    /// </summary>
    private int Copy()
    {
        var c = this.Peek();
        if (c < 0)
        {
            throw CreateIncompleteException();
        }

        this.text.WriteByte((byte)c);
        this.Skip(1);
        return c;
    }

    private void Skip(int length) => this.position += length;

    /// <summary>
    /// Gets one of the last bytes of the statement, -1 if it is shorter.
    /// </summary>
    private int GetLast(int distance) =>
        this.text.Length < distance ? -1 : this.text.GetBuffer()[this.text.Length - distance];

    /// <summary>
    /// Gets a byte without reading it, -1 at the end of the file.
    /// </summary>
    private int Peek(int offset = 0)
    {
        if (this.position + offset >= this.count)
        {
            this.Fill(offset + 1);
        }

        return this.position + offset < this.count ? this.buffer[this.position + offset] : -1;
    }

    private void Fill(int needed)
    {
        this.count -= this.position;
        this.buffer.AsSpan(this.position, this.count).CopyTo(this.buffer);
        this.position = 0;
        while (this.count < needed)
        {
            var read = this.stream.Read(this.buffer, this.count, this.buffer.Length - this.count);
            if (read == 0)
            {
                break;
            }

            this.count += read;
        }
    }
}
