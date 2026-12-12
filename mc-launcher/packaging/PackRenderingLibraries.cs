using System.IO.Compression;
using System.Security.Cryptography;

var destination = args[0];
foreach (var source in args.Skip(1))
{
    using var input = File.OpenRead(source);
    var path = Path.Combine(destination, Path.GetFileName(source) + ".br");
    using (var output = File.Create(path + ".tmp"))
    {
        output.Write(SHA256.HashData(input));
        input.Position = 0;
        using var stream = new BrotliStream(output, CompressionLevel.SmallestSize);
        input.CopyTo(stream);
    }
    File.Move(path + ".tmp", path, overwrite: true);
}
