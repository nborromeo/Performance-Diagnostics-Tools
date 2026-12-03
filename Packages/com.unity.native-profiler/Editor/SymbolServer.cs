using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NativeProfiler
{
    /// <summary>CodeView (RSDS) record of a PE image: identifies the matching PDB on a symbol server.</summary>
    internal sealed class PdbIdentity
    {
        public string PdbPath;  // as embedded by the linker (often a build machine path)
        public string PdbName;  // file name only
        public Guid Signature;
        public int Age;

        /// <summary>Symbol store key: GUID (no dashes, upper case) followed by the age in hex.</summary>
        public string Key => Signature.ToString("N").ToUpperInvariant() + Age.ToString("X");

        public static PdbIdentity Read(string imagePath)
        {
            try
            {
                using (var stream = File.OpenRead(imagePath))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadUInt16() != 0x5A4D) // MZ
                        return null;
                    stream.Position = 0x3C;
                    var peOffset = reader.ReadInt32();
                    stream.Position = peOffset;
                    if (reader.ReadUInt32() != 0x00004550) // PE\0\0
                        return null;
                    reader.ReadUInt16(); // Machine
                    var sectionCount = reader.ReadUInt16();
                    stream.Position += 12;
                    var optionalSize = reader.ReadUInt16();
                    reader.ReadUInt16(); // Characteristics
                    var optionalStart = stream.Position;
                    var magic = reader.ReadUInt16();
                    var dataDirOffset = magic == 0x20B ? 112 : 96; // PE32+ : PE32
                    stream.Position = optionalStart + dataDirOffset + 6 * 8; // IMAGE_DIRECTORY_ENTRY_DEBUG
                    var debugRva = reader.ReadUInt32();
                    var debugSize = reader.ReadUInt32();
                    if (debugRva == 0 || debugSize == 0)
                        return null;

                    stream.Position = optionalStart + optionalSize;
                    var sections = new List<(uint va, uint size, uint raw)>();
                    for (var i = 0; i < sectionCount; i++)
                    {
                        stream.Position += 8; // Name
                        var virtualSize = reader.ReadUInt32();
                        var virtualAddress = reader.ReadUInt32();
                        var rawSize = reader.ReadUInt32();
                        var rawPointer = reader.ReadUInt32();
                        stream.Position += 16;
                        sections.Add((virtualAddress, Math.Max(virtualSize, rawSize), rawPointer));
                    }

                    long RvaToOffset(uint rva)
                    {
                        foreach (var (va, size, raw) in sections)
                            if (rva >= va && rva < va + size)
                                return raw + (rva - va);
                        return -1;
                    }

                    var debugOffset = RvaToOffset(debugRva);
                    if (debugOffset < 0)
                        return null;
                    for (var i = 0; i < debugSize / 28; i++)
                    {
                        stream.Position = debugOffset + i * 28 + 12;
                        var type = reader.ReadUInt32();
                        var dataSize = reader.ReadUInt32();
                        reader.ReadUInt32(); // AddressOfRawData
                        var pointer = reader.ReadUInt32();
                        if (type != 2 || dataSize < 24) // IMAGE_DEBUG_TYPE_CODEVIEW
                            continue;
                        stream.Position = pointer;
                        if (reader.ReadUInt32() != 0x53445352) // RSDS
                            continue;
                        var guid = new Guid(reader.ReadBytes(16));
                        var age = reader.ReadInt32();
                        var nameBytes = reader.ReadBytes((int)dataSize - 24);
                        var end = Array.IndexOf(nameBytes, (byte)0);
                        var pdbPath = Encoding.UTF8.GetString(nameBytes, 0, end < 0 ? nameBytes.Length : end);
                        return new PdbIdentity
                        {
                            PdbPath = pdbPath,
                            PdbName = Path.GetFileName(pdbPath.Replace('/', '\\')),
                            Signature = guid,
                            Age = age,
                        };
                    }
                }
            }
            catch (Exception)
            {
                // Unreadable / not a PE: no PDB identity.
            }
            return null;
        }
    }

    /// <summary>
    /// Minimal symbol server client (symstore layout: server/pdb/KEY/pdb), so the tool doesn't depend on
    /// symsrv.dll, which isn't shipped with Windows. Downloads go to a per-user cache shared by all projects and
    /// run in parallel: most of the time goes into latency (redirects, 404s for PDBs a server doesn't have).
    /// </summary>
    internal static class SymbolServer
    {
        public const string MicrosoftServer = "https://msdl.microsoft.com/download/symbols";
        public const string UnityServer = "https://symbolserver.unity3d.com";
        /// <summary>Concurrent PDB downloads (settable for tests).</summary>
        public static int ParallelDownloads = 16;
        const string k_MissingMarker = "missing.txt";
        static readonly TimeSpan k_RetryMissingAfter = TimeSpan.FromDays(1);

        static string s_CacheRoot;

        /// <summary>Per-user PDB cache (symstore layout). Settable for tests.</summary>
        public static string CacheRoot
        {
            get => s_CacheRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NativeProfiler", "Symbols");
            set => s_CacheRoot = value;
        }

        public static string CacheDirectory(PdbIdentity id) => Path.Combine(CacheRoot, id.PdbName, id.Key);

        public static bool IsCached(PdbIdentity id) => File.Exists(Path.Combine(CacheDirectory(id), id.PdbName));

        /// <summary>A previous lookup found the PDB on no server (retried after a day).</summary>
        public static bool IsKnownMissing(PdbIdentity id)
        {
            var marker = Path.Combine(CacheDirectory(id), k_MissingMarker);
            return File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < k_RetryMissingAfter;
        }

        /// <summary>
        /// Downloads every PDB that isn't cached yet, <paramref name="maxParallel"/> at a time. Each request carries the
        /// server order to try (e.g. Microsoft first for Windows binaries, so they don't wait on a 404 from Unity's server).
        /// </summary>
        public static void FetchAll(IList<(PdbIdentity id, IList<string> servers)> requests, int maxParallel, Action<string> progress)
        {
            // The .NET/Mono default is 2 connections per host, which would serialize everything again.
            if (ServicePointManager.DefaultConnectionLimit < maxParallel * 2)
                ServicePointManager.DefaultConnectionLimit = maxParallel * 2;

            var unique = new List<(PdbIdentity id, IList<string> servers)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in requests)
                if (seen.Add(CacheDirectory(r.id)) && !IsCached(r.id) && !IsKnownMissing(r.id))
                    unique.Add(r);
            if (unique.Count == 0)
                return;

            var tracker = new DownloadTracker(unique.Count, progress);
            Parallel.ForEach(unique, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallel) }, r =>
            {
                tracker.Begin(r.id.PdbName);
                try { Fetch(r.id, r.servers, bytes => tracker.Bytes(r.id.PdbName, bytes)); }
                finally { tracker.End(r.id.PdbName); }
            });
        }

        /// <summary>Returns the directory holding the PDB in the cache, downloading it first if needed. Null if unavailable.</summary>
        static string Fetch(PdbIdentity id, IList<string> servers, Action<long> onBytes)
        {
            var dir = CacheDirectory(id);
            var target = Path.Combine(dir, id.PdbName);
            if (File.Exists(target))
                return dir;

            Directory.CreateDirectory(dir);
            foreach (var server in servers)
            {
                var root = server.TrimEnd('/');
                if (TryDownload($"{root}/{id.PdbName}/{id.Key}/{id.PdbName}", target, onBytes))
                    return dir;

                // Compressed variant (pdb -> pd_), a single-file cabinet.
                var compressedName = id.PdbName.Substring(0, id.PdbName.Length - 1) + "_";
                var compressed = Path.Combine(dir, compressedName);
                if (TryDownload($"{root}/{id.PdbName}/{id.Key}/{compressedName}", compressed, onBytes))
                {
                    Expand(compressed, target);
                    TryDelete(compressed);
                    if (File.Exists(target))
                        return dir;
                }
            }
            try { File.WriteAllText(Path.Combine(dir, k_MissingMarker), string.Join("\n", servers)); }
            catch (IOException) { }
            return null;
        }

        /// <summary>Files above this size are fetched as several concurrent byte ranges: blob storage throttles each stream.</summary>
        const long k_RangedThreshold = 16L << 20;
        const int k_RangeCount = 8;

        static HttpWebRequest CreateRequest(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "Microsoft-Symbol-Server/10.0.0.0";
            request.AllowAutoRedirect = true;
            request.Timeout = 30000;
            request.ReadWriteTimeout = 60000;
            return request;
        }

        static bool TryDownload(string url, string destination, Action<long> onBytes)
        {
            var temp = destination + ".download";
            try
            {
                long done = 0;
                using (var response = (HttpWebResponse)CreateRequest(url).GetResponse())
                {
                    var length = response.ContentLength;
                    var ranged = length > k_RangedThreshold && string.Equals(response.Headers["Accept-Ranges"], "bytes", StringComparison.OrdinalIgnoreCase);
                    if (ranged)
                    {
                        // The redirect is resolved: fetch slices of the final URL in parallel instead of this single stream.
                        var finalUrl = response.ResponseUri.AbsoluteUri;
                        response.Close();
                        DownloadRanges(finalUrl, temp, length, bytes => onBytes?.Invoke(Interlocked.Add(ref done, bytes)));
                    }
                    else
                    {
                        using (var input = response.GetResponseStream())
                        using (var output = File.Create(temp))
                            Copy(input, output, bytes => onBytes?.Invoke(done += bytes));
                    }
                }
                if (File.Exists(destination))
                    File.Delete(destination);
                File.Move(temp, destination);
                return true;
            }
            catch (Exception)
            {
                TryDelete(temp);
                return false;
            }
        }

        static void DownloadRanges(string url, string path, long length, Action<long> onBytes)
        {
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                file.SetLength(length);

            // Dedicated threads: these block on I/O and already run inside the thread-pool-bound FetchAll loop.
            var chunk = (length + k_RangeCount - 1) / k_RangeCount;
            Exception failure = null;
            var threads = new Thread[k_RangeCount];
            for (var t = 0; t < k_RangeCount; t++)
            {
                var index = t;
                threads[t] = new Thread(() =>
                {
                    try { DownloadRange(url, path, length, chunk, index, onBytes); }
                    catch (Exception e) { Interlocked.CompareExchange(ref failure, e, null); }
                }) { IsBackground = true, Name = "NativeProfiler PDB range" };
                threads[t].Start();
            }
            foreach (var thread in threads)
                thread.Join();
            if (failure != null)
                throw failure;
        }

        static void DownloadRange(string url, string path, long length, long chunk, int i, Action<long> onBytes)
        {
            var from = i * chunk;
            var to = Math.Min(length, from + chunk) - 1;
            if (from > to)
                return;
            var request = CreateRequest(url);
            request.AddRange(from, to);
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new WebException("Server ignored the range request.");
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    output.Position = from;
                    long received = 0;
                    Copy(input, output, bytes =>
                    {
                        received += bytes;
                        onBytes(bytes);
                    });
                    if (received != to - from + 1)
                        throw new WebException($"Range {from}-{to} truncated.");
                }
            }
        }

        static void Copy(Stream input, Stream output, Action<long> onChunk)
        {
            var buffer = new byte[1 << 16];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                onChunk(read);
            }
        }

        /// <summary>Aggregates the progress of concurrent downloads into one status line, at most 4 times per second.</summary>
        sealed class DownloadTracker
        {
            readonly int m_Total;
            readonly Action<string> m_Progress;
            readonly Dictionary<string, long> m_Active = new Dictionary<string, long>();
            readonly Stopwatch m_Clock = Stopwatch.StartNew();
            long m_FinishedBytes;
            int m_Finished;
            long m_LastReport = -1000;

            public DownloadTracker(int total, Action<string> progress)
            {
                m_Total = total;
                m_Progress = progress;
            }

            public void Begin(string name)
            {
                lock (m_Active) m_Active[name] = 0;
                Report(true);
            }

            public void Bytes(string name, long bytes)
            {
                lock (m_Active) m_Active[name] = bytes;
                Report(false);
            }

            public void End(string name)
            {
                lock (m_Active)
                {
                    m_Active.TryGetValue(name, out var bytes);
                    m_FinishedBytes += bytes;
                    m_Finished++;
                    m_Active.Remove(name);
                }
                Report(true);
            }

            void Report(bool force)
            {
                if (m_Progress == null)
                    return;
                string status;
                lock (m_Active)
                {
                    var now = m_Clock.ElapsedMilliseconds;
                    if (!force && now - m_LastReport < 250)
                        return;
                    m_LastReport = now;
                    var bytes = m_FinishedBytes;
                    foreach (var b in m_Active.Values)
                        bytes += b;
                    var names = string.Join(", ", m_Active.Keys.Take(4)) + (m_Active.Count > 4 ? "…" : "");
                    status = $"Downloading PDBs: {m_Finished}/{m_Total} done, {m_Active.Count} in flight, {bytes / 1048576.0:0} MB" +
                             (m_Active.Count > 0 ? $" ({names})" : "");
                }
                m_Progress(status);
            }
        }

        static void Expand(string cab, string destination)
        {
            var expand = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "expand.exe");
            var psi = new ProcessStartInfo(expand, $"\"{cab}\" \"{destination}\"") { UseShellExecute = false, CreateNoWindow = true };
            using (var p = Process.Start(psi))
                p?.WaitForExit(120000);
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
