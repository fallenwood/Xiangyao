namespace Xiangyao.Acme;

using System.Text;

public sealed record AcmeCertificateBundle(byte[] Pkcs12, string FullChainPem) {
  /// <summary>Saves the full certificate chain as PEM and with its private key as PKCS#12.</summary>
  public void Save(string directory, string filename) {
    Directory.CreateDirectory(directory);
    WriteAtomically(Path.Combine(directory, $"{filename}.pem"), Encoding.UTF8.GetBytes(this.FullChainPem));
    WriteAtomically(Path.Combine(directory, $"{filename}.pfx"), this.Pkcs12);
  }

  private static void WriteAtomically(string path, byte[] data) {
    var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
    try {
      var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
      if (!OperatingSystem.IsWindows()) {
        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      }
      using (var file = new FileStream(temporaryPath, options)) {
        file.Write(data);
      }
      File.Move(temporaryPath, path, overwrite: true);
    } finally {
      File.Delete(temporaryPath);
    }
  }
}
