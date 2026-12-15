using Microsoft.Data.Sqlite;
using ImageMagick;

namespace MiusicMaster.Services;

public record Sticker(string Name)
{
    public string Url => "/api/stickers/" + Name;
}

public class StickerStore
{
    public const int MaxBytes = 5 * 1024 * 1024;
    private readonly string _connectionString;

    public StickerStore(IWebHostEnvironment env, IConfiguration config)
    {
        var folder = config["StickerDirectory"] ?? Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(folder);
        _connectionString = new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(folder, "stickers.db")
        }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Stickers (
                Id INTEGER PRIMARY KEY,
                Name TEXT NOT NULL UNIQUE,
                Mime TEXT NOT NULL,
                Content BLOB NOT NULL
            )
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    public List<Sticker> List()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Name FROM Stickers ORDER BY Id DESC";
        using var rows = cmd.ExecuteReader();
        var items = new List<Sticker>();
        while (rows.Read()) items.Add(new(rows.GetString(0)));
        return items;
    }

    public bool ContainsUrl(string url)
    {
        const string prefix = "/api/stickers/";
        if (!url.StartsWith(prefix, StringComparison.Ordinal) || url.Length > prefix.Length + 32) return false;
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM Stickers WHERE Name = $name";
        cmd.Parameters.AddWithValue("$name", url[prefix.Length..]);
        return cmd.ExecuteScalar() != null;
    }

    public IResult Read(string name, HttpResponse response)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Mime, Content FROM Stickers WHERE Name = $name";
        cmd.Parameters.AddWithValue("$name", name);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return Results.NotFound();
        response.Headers.CacheControl = "public,max-age=86400,immutable";
        response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes((byte[])row[1], row.GetString(0));
    }

    public bool Add(string name, byte[] bytes, bool square)
    {
        var format = bytes switch
        {
            [0xff, 0xd8, 0xff, ..] => MagickFormat.Jpeg,
            [137, 80, 78, 71, 13, 10, 26, 10, ..] => MagickFormat.Png,
            _ when bytes.AsSpan().StartsWith("GIF89a"u8) || bytes.AsSpan().StartsWith("GIF87a"u8) => MagickFormat.Gif,
            _ when bytes.Length >= 12 && bytes.AsSpan().StartsWith("RIFF"u8)
                && bytes.AsSpan(8).StartsWith("WEBP"u8) => MagickFormat.WebP,
            _ => throw new InvalidDataException()
        };
        var settings = new MagickReadSettings { Format = format, FrameCount = 101 };
        using var images = new MagickImageCollection();
        images.Ping(bytes, settings);
        if (images.Count is < 1 or > 100) throw new InvalidDataException();
        var width = images.Max(frame => Math.Max(frame.Page.Width, frame.Width));
        var height = images.Max(frame => Math.Max(frame.Page.Height, frame.Height));
        if (width > 4096 || height > 4096 || (long)width * height * images.Count > 20_000_000)
            throw new InvalidDataException();

        images.Read(bytes, settings);
        if (images.Count > 1) images.Coalesce();
        foreach (var frame in images)
        {
            frame.AutoOrient();
            frame.Strip();
            if (square)
            {
                var side = Math.Min(frame.Width, frame.Height);
                frame.Crop(side, side, Gravity.Center);
                frame.ResetPage();
            }
            if (frame.Width > 384 || frame.Height > 384) frame.Resize(384, 384);
        }
        var animated = images.Count > 1;
        var output = images.ToByteArray(animated ? MagickFormat.Gif : MagickFormat.Png);
        if (output.Length > MaxBytes) throw new InvalidDataException();

        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Stickers (Name, Mime, Content) VALUES ($name, $mime, $content)
            ON CONFLICT(Name) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$mime", animated ? "image/gif" : "image/png");
        cmd.Parameters.AddWithValue("$content", output);
        return cmd.ExecuteNonQuery() == 1;
    }
}
