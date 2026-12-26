using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SkyLaunch {
 internal sealed class Logger : IDisposable {
  const int MaxLineLength = 512;
  static readonly Regex BearerRegex = new Regex(@"Bearer\s+[A-Za-z0-9\-_\.~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
  static readonly Regex SecretParamRegex = new Regex(@"(token|cookie|authorization|password|sessionid|set-cookie)\s*[:=]\s*[^\s;,&""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
  static readonly Regex QueryStringRegex = new Regex(@"(https?://[^\s\?#]+)\?[^\s#]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

  readonly object gate = new object();
  readonly string directory;
  readonly string currentFile;
  readonly string previousFile;
  readonly long maxBytes;
  bool disposed;

  internal Logger()
   : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkydiveLauncher"), 262144) {
  }

  internal Logger(string directoryPath, long maxFileBytes) {
   directory = directoryPath;
   maxBytes = maxFileBytes > 4096 ? maxFileBytes : 262144;
   currentFile = Path.Combine(directory, "launcher.log");
   previousFile = Path.Combine(directory, "launcher.previous.log");
  }

  internal string DirectoryPath {
   get { return directory; }
  }

  internal string LogFilePath {
   get { return currentFile; }
  }

  internal static string Sanitize(string message) {
   if (String.IsNullOrEmpty(message)) return "";
   string cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
   if (cleaned.Length > MaxLineLength) {
    cleaned = cleaned.Substring(0, MaxLineLength) + "...";
   }
   cleaned = BearerRegex.Replace(cleaned, "Bearer [redacted]");
   cleaned = SecretParamRegex.Replace(cleaned, "$1=[redacted]");
   cleaned = QueryStringRegex.Replace(cleaned, "$1?[redacted]");
   return cleaned;
  }

  internal void Write(string message) {
   string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + Sanitize(message) + Environment.NewLine;
   lock (gate) {
    if (disposed) return;
    try {
     Directory.CreateDirectory(directory);
     RotateIfNeeded();
     byte[] bytes = new UTF8Encoding(false).GetBytes(line);
     using (var fs = new FileStream(currentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) {
      fs.Write(bytes, 0, bytes.Length);
     }
    } catch { }
   }
  }

  void RotateIfNeeded() {
   try {
    var info = new FileInfo(currentFile);
    if (info.Exists && info.Length >= maxBytes) {
     File.Copy(currentFile, previousFile, true);
     using (var fs = new FileStream(currentFile, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite)) {
      fs.SetLength(0);
     }
    }
   } catch { }
  }

  internal void Flush() {
   lock (gate) {
    // Each Write flushes synchronously via FileStream disposal.
   }
  }

  public void Dispose() {
   lock (gate) {
    disposed = true;
   }
  }
 }
}
