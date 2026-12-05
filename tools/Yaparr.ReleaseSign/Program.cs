using System.Security.Cryptography;
using Yaparr.Updates;

// Makes the key releases are signed with, and signs a release (docs/installer-and-updates.md).
//   keygen <private-key-file>                          writes a new private key there and its public half to <private-key-file>.pub
//   sign --version <1.2.3> --out <file> <installer>... signs the installers with the key in the environment variable UPDATE_SIGNING_KEY

if (args is ["keygen", var path])
{
    var (secret, publicKey) = UpdateSignature.NewKey();
    // An existing key is never written over (CreateNew below refuses it too).
    if (File.Exists(path)) return Fail($"{path} already exists, so no key was made.");
    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    using (var writer = new StreamWriter(path, options)) writer.Write(secret);
    File.WriteAllText(path + ".pub",
        $"public static readonly UpdatePublicKey? ReleaseKey = new(\n    \"{publicKey.Ecdsa}\",\n    \"{publicKey.MlDsa}\");\n");
    Console.WriteLine($"Private key written to {path}. Public key written to {path}.pub.");
    return 0;
}

if (args is ["sign", "--version", var version, "--out", var output, .. var installers] && installers.Length > 0)
{
    var secret = Environment.GetEnvironmentVariable("UPDATE_SIGNING_KEY");
    if (string.IsNullOrWhiteSpace(secret)) return Fail("There is no UPDATE_SIGNING_KEY, so the release cannot be signed.");
    if (UpdateSignature.ReleaseKey is not { } key) return Fail("The app has no release key built in (UpdateSignature.ReleaseKey).");

    var files = new List<UpdateFile>();
    foreach (var installer in installers)
    {
        using var stream = File.OpenRead(installer);
        files.Add(new UpdateFile(Path.GetFileName(installer), stream.Length, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()));
    }
    var signed = UpdateSignature.Sign(secret, new UpdateManifest(version, files, SecurityUpdates.Level));
    // A key that does not belong to the one in the app would publish a release no app accepts.
    if (UpdateSignature.Read(signed, key) is null) return Fail("UPDATE_SIGNING_KEY is not the private half of the key built into the app.");
    File.WriteAllBytes(output, signed);
    foreach (var file in files) Console.WriteLine($"signed {file.Name}  {file.Sha256}");
    return 0;
}

return Fail("usage: keygen <private-key-file> | sign --version <1.2.3> --out <file> <installer>...");

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
