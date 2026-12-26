using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace SkyLaunch {
 // Read only the top-level setup markers. Never create or amend a preference file here.
 internal static class SetupState {
  internal enum Kind { Unknown, NoFile, Empty, Pending, Saved, Ambiguous }
  internal enum LocationKind { None, Standard, PackageCache, LoginMismatchFallback, MultipleConsistent, Ambiguous, Unknown }

  internal struct Detail {
   internal Kind state;
   internal LocationKind location;
   internal DateTime lastWriteUtc;
   internal long size;
   internal bool loginDiffers;
  }

  sealed class Candidate {
   internal string path;
   internal LocationKind location;
  }

  const string Finished = "skydive.bundledSetupComplete", Step = "skydive.bundledSetupStep";
  const int Limit = 4 * 1024 * 1024;

  internal static string Describe(Kind state) {
   switch (state) {
    case Kind.Saved: return "已保存完成标记";
    case Kind.Pending: return "有设置进度，尚未完成";
    case Kind.Empty: return "未写入完成标记";
    case Kind.NoFile: return "未找到设置记录";
    case Kind.Ambiguous: return "多份记录，无法确认";
    default: return "暂时无法确认";
   }
  }

  internal static string DescribeLocation(LocationKind loc) {
   switch (loc) {
    case LocationKind.Standard: return "LocalAppData";
    case LocationKind.PackageCache: return "PackageCache";
    case LocationKind.LoginMismatchFallback: return "LoginMismatchFallback";
    case LocationKind.MultipleConsistent: return "MultipleConsistent";
    case LocationKind.Ambiguous: return "Ambiguous";
    case LocationKind.None: return "None";
    default: return "Unknown";
   }
  }

  static bool Ordinary(string path) {
   return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
  }

  // Only consider the private alternate directory prepared for THIS user.
  static bool PrivateFolder(string folder) {
   if (!Directory.Exists(folder) || !Ordinary(folder)) return false;
   var acl = Directory.GetAccessControl(folder);
   if (!acl.AreAccessRulesProtected || acl.GetOwner(typeof(SecurityIdentifier)).Value != "S-1-5-32-544") return false;
   string me = WindowsIdentity.GetCurrent().User.Value;
   bool own = false;
   foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
    if (rule.AccessControlType != AccessControlType.Allow) continue;
    var sid = rule.IdentityReference.Value;
    if (sid == me) own = true;
    else if (sid != "S-1-5-18" && sid != "S-1-5-32-544") return false;
   }
   return own;
  }

  internal static Kind Read() {
   return ReadDetail().state;
  }

  static Detail ReadSingleFile(string path, LocationKind loc, bool loginDiffers) {
   var detail = new Detail { state = Kind.Unknown, location = loc, loginDiffers = loginDiffers };
   try {
    var info = new FileInfo(path);
    detail.lastWriteUtc = info.LastWriteTimeUtc;
    detail.size = info.Length;
    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
     if (file.Length == 0) { detail.state = Kind.Empty; return detail; }
     if (file.Length > Limit) { detail.state = Kind.Unknown; return detail; }
     var data = new byte[(int)file.Length];
     int off = 0;
     while (off < data.Length) {
      int n = file.Read(data, off, data.Length - off);
      if (n <= 0) { detail.state = Kind.Unknown; return detail; }
      off += n;
     }
     try { detail.state = Parse(data); }
     finally { Array.Clear(data, 0, data.Length); }
     return detail;
    }
   } catch {
    return detail;
   }
  }

  internal static Detail EvaluateCandidates(List<KeyValuePair<string, LocationKind>> found, bool loginDiffers) {
   if (found.Count == 0) return new Detail { state = Kind.NoFile, location = LocationKind.None, loginDiffers = loginDiffers };
   if (found.Count == 1) return ReadSingleFile(found[0].Key, found[0].Value, loginDiffers);

   bool allSaved = true;
   DateTime newest = DateTime.MinValue;
   long newestSize = 0;
   Kind firstState = Kind.Unknown;
   bool allEqual = true;
   for (int i = 0; i < found.Count; i++) {
    var d = ReadSingleFile(found[i].Key, found[i].Value, loginDiffers);
    if (i == 0) firstState = d.state;
    else if (d.state != firstState) allEqual = false;
    if (d.state != Kind.Saved) allSaved = false;
    if (d.lastWriteUtc >= newest) { newest = d.lastWriteUtc; newestSize = d.size; }
   }
   if (allSaved) {
    return new Detail {
     state = Kind.Saved,
     location = LocationKind.MultipleConsistent,
     lastWriteUtc = newest,
     size = newestSize,
     loginDiffers = loginDiffers
    };
   }
   if (!allEqual) {
    return new Detail { state = Kind.Ambiguous, location = LocationKind.Ambiguous, loginDiffers = loginDiffers };
   }
   return new Detail {
    state = firstState,
    location = LocationKind.MultipleConsistent,
    lastWriteUtc = newest,
    size = newestSize,
    loginDiffers = loginDiffers
   };
  }

  internal static Detail ReadDetail() {
   bool loginDiffers = false;
   try {
    string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    string login = Environment.UserName;
    loginDiffers = !String.IsNullOrEmpty(login) && !String.Equals(login, Path.GetFileName(user), StringComparison.OrdinalIgnoreCase);

    string tasks = Path.Combine(user, ".codex", "skydive", "tasks");
    if (!Directory.Exists(tasks) || !Ordinary(tasks)) {
     return new Detail { state = Kind.NoFile, location = LocationKind.None, loginDiffers = loginDiffers };
    }
    var suites = Directory.EnumerateDirectories(tasks, "com.openai.skydive.*")
     .Where(x => Regex.IsMatch(Path.GetFileName(x), @"\Acom\.openai\.skydive\.[0-9a-f]{64}\z") && Ordinary(x)).Take(2).ToArray();
    if (suites.Length == 0) return new Detail { state = Kind.NoFile, location = LocationKind.None, loginDiffers = loginDiffers };
    if (suites.Length > 1) return new Detail { state = Kind.Ambiguous, location = LocationKind.Ambiguous, loginDiffers = loginDiffers };

    string name = Path.GetFileName(suites[0]) + ".plist";
    var candidates = new List<Candidate> {
     new Candidate { path = Path.Combine(local, name), location = LocationKind.Standard },
     new Candidate { path = Path.Combine(local, "Packages", Bridge.Family, "LocalCache", "Local", name), location = LocationKind.PackageCache }
    };
    if (loginDiffers && Regex.IsMatch(login, @"\A[a-zA-Z0-9_-]{1,64}\z")) {
     string root = Path.Combine(Directory.GetParent(user).FullName, login);
     string app = Path.Combine(root, "AppData"), alt = Path.Combine(app, "Local");
     if (PrivateFolder(root) && PrivateFolder(app) && PrivateFolder(alt)) {
      candidates.Add(new Candidate { path = Path.Combine(alt, name), location = LocationKind.LoginMismatchFallback });
     }
    }

    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var found = new List<KeyValuePair<string, LocationKind>>();
    for (int i = 0; i < candidates.Count; i++) {
     var cand = candidates[i];
     if (File.Exists(cand.path) && Ordinary(cand.path) && seen.Add(cand.path)) {
      found.Add(new KeyValuePair<string, LocationKind>(cand.path, cand.location));
     }
    }
    return EvaluateCandidates(found, loginDiffers);
   } catch {
    return new Detail { state = Kind.Unknown, location = LocationKind.Unknown, loginDiffers = loginDiffers };
   }
  }

  internal static Kind Parse(byte[] bytes) {
   try {
    if (bytes == null || bytes.Length == 0 || bytes.Length > Limit) return Kind.Unknown;
    if (bytes.Length >= 8 && Encoding.ASCII.GetString(bytes, 0, 8) == "bplist00") return Binary(bytes);
    var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true, IgnoreComments = true, MaxCharactersInDocument = Limit };
    using (var stream = new MemoryStream(bytes, false))
    using (var r = XmlReader.Create(stream, settings)) {
     if (r.MoveToContent() != XmlNodeType.Element || r.LocalName != "plist") return Kind.Unknown;
     r.ReadStartElement("plist");
     if (r.MoveToContent() != XmlNodeType.Element || r.LocalName != "dict") return Kind.Unknown;
     if (r.IsEmptyElement) return Kind.Empty;
     r.ReadStartElement("dict");
     bool saved = false, pending = false;
     while (r.MoveToContent() == XmlNodeType.Element) {
      if (r.Name != "key") return Kind.Unknown;
      string name = r.ReadElementContentAsString();
      if (r.MoveToContent() != XmlNodeType.Element) return Kind.Unknown;
      if (name == Finished) {
       if (r.Name != "true" && r.Name != "false") return Kind.Unknown;
       saved = r.Name == "true";
      }
      if (name == Step) pending = true;
      r.Skip();
     }
     r.ReadEndElement();
     r.ReadEndElement();
     return saved ? Kind.Saved : pending ? Kind.Pending : Kind.Empty;
    }
   } catch {
    return Kind.Unknown;
   }
  }

  static int Number(byte[] data, int at, int n) {
   if (n < 1 || n > 8 || at < 0 || at > data.Length - n) throw new InvalidDataException();
   int value = 0;
   for (int i = 0; i < n; i++) value = checked(value * 256 + data[at + i]);
   return value;
  }

  static int Length(byte[] bytes, ref int pos) {
   int count = bytes[pos++] & 15;
   if (count != 15) return count;
   int type = bytes[pos++];
   if (type < 16 || type > 19) throw new InvalidDataException();
   int n = 1 << (type & 15);
   count = Number(bytes, pos, n);
   pos += n;
   return count;
  }

  // Read the root dictionary only. Do not decode any non-setup values, task data or lists.
  static Kind Binary(byte[] data) {
   int tail = data.Length - 32;
   if (tail < 9) return Kind.Unknown;
   int os = data[tail + 6], rs = data[tail + 7], count = Number(data, tail + 8, 8);
   int root = Number(data, tail + 16, 8), start = Number(data, tail + 24, 8);
   if (os < 1 || os > 8 || rs < 1 || rs > 8 || count <= 0 || start < 9 || start > tail || count > (tail - start) / os) return Kind.Unknown;
   Func<int, int> entry = index => {
    if (index < 0 || index >= count) throw new InvalidDataException();
    int p = Number(data, start + index * os, os);
    if (p < 8 || p >= start) throw new InvalidDataException();
    return p;
   };
   int pos = entry(root);
   if ((data[pos] >> 4) != 13) return Kind.Unknown;
   int n = Length(data, ref pos);
   if (n > 16384 || n > (start - pos) / (2 * rs)) return Kind.Unknown;
   bool saved = false, pending = false;
   for (int i = 0; i < n; i++) {
    int key = entry(Number(data, pos + i * rs, rs));
    int format = data[key] >> 4;
    if (format != 5 && format != 6 && format != 7) continue;
    int len = Length(data, ref key);
    if (len != Finished.Length && len != Step.Length) continue;
    int size = format == 6 ? 2 * len : len;
    if (key > start - size) return Kind.Unknown;
    Encoding enc = format == 6 ? Encoding.BigEndianUnicode : (format == 7 ? Encoding.UTF8 : Encoding.ASCII);
    string name = enc.GetString(data, key, size);
    if (name == Step) pending = true;
    if (name != Finished) continue;
    byte val = data[entry(Number(data, pos + (i + n) * rs, rs))];
    if (val != 8 && val != 9) return Kind.Unknown;
    saved = val == 9;
   }
   return saved ? Kind.Saved : pending ? Kind.Pending : Kind.Empty;
  }
 }
}
