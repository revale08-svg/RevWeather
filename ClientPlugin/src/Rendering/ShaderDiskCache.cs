using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Revale.Weather
{
    internal sealed class ShaderDiskCache
    {
        const int MaxBytecodeSize = 16 * 1024 * 1024;
        const int DigestSize = 32;
        const int KeyLength = 2 * DigestSize;
        const int HeaderSize = 8 + KeyLength + DigestSize;
        const uint CacheVersion = 1;
        const uint Dxbc = 0x43425844;
        static readonly Regex CommentsOrStrings = new Regex("\"[^\"\\r\\n]*\"|//[^\\r\\n]*|/\\*[\\s\\S]*?\\*/", RegexOptions.CultureInvariant);
        static readonly Regex IncludeDirective = new Regex(@"^[^\S\r\n]*#[^\S\r\n]*include\b([^\r\n]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex IncludePath = new Regex("^\\s*(?:\"([^\"]+)\"|<([^>]+)>)\\s*$", RegexOptions.CultureInvariant);
        readonly string _directory;

        internal ShaderDiskCache(string directory) { _directory = directory; }

        // A cache miss must not change compiler behavior. Unsupported include syntax bypasses
        // the cache and leaves include resolution and diagnostics to FXC.
        internal static string ComputeKey(string source, string gameRoot, string entry, string profile,
            string compiler, int flags, IReadOnlyList<KeyValuePair<string, string>> macros, bool engineIncludes)
        {
            try
            {
                using (var sha = SHA256.Create())
                using (var hashStream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
                using (var recipe = new BinaryWriter(hashStream, Encoding.UTF8, true))
                {
                    recipe.Write(CacheVersion);
                    recipe.Write(compiler);
                    recipe.Write(entry);
                    recipe.Write(profile);
                    recipe.Write(flags);
                    recipe.Write(engineIncludes);
                    recipe.Write(macros == null ? 0 : macros.Count);
                    if (macros != null)
                        for (int i = 0; i < macros.Count; i++)
                        {
                            WriteNullable(recipe, macros[i].Key);
                            WriteNullable(recipe, macros[i].Value);
                        }
                    string fullPath = Path.GetFullPath(source);
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    if (!HashSource(fullPath, Path.GetDirectoryName(fullPath), gameRoot, engineIncludes, recipe, seen, 0))
                        return null;
                    recipe.Flush();
                    hashStream.FlushFinalBlock();
                    return BitConverter.ToString(sha.Hash).Replace("-", string.Empty);
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { return null; }
        }

        static void WriteNullable(BinaryWriter writer, string text)
        {
            writer.Write(text != null);
            if (text != null) writer.Write(text);
        }

        static bool HashSource(string source, string pluginRoot, string gameRoot, bool engineIncludes,
            BinaryWriter recipe, HashSet<string> seen, int depth)
        {
            if (depth > 64 || seen.Count > 256) return false;
            // Retain the resolved path as well as content (FXC may expand __FILE__).
            recipe.Write(source);
            if (!seen.Add(source)) return true;
            using (var file = File.OpenRead(source))
            {
                if (file.Length > 1024 * 1024) return false;
                recipe.Write(file.Length);
                using (var sha = SHA256.Create()) recipe.Write(sha.ComputeHash(file));
                file.Position = 0;
                string text;
                using (var reader = new StreamReader(file, Encoding.UTF8, true, 4096, true))
                    text = reader.ReadToEnd();
                // FXC joins escaped physical lines before removing comments or reading directives.
                if (text.IndexOf('\\') >= 0)
                    text = text.Replace("\\\r\n", string.Empty).Replace("\\\n", string.Empty);
                text = CommentsOrStrings.Replace(text, m => m.Value[0] == '"' ? m.Value :
                    m.Value.IndexOf('\n') >= 0 ? "\n" : " ");
                foreach (Match include in IncludeDirective.Matches(text))
                {
                    var parsed = IncludePath.Match(include.Groups[1].Value);
                    if (!parsed.Success) return false;
                    bool local = parsed.Groups[1].Success;
                    string name = parsed.Groups[local ? 1 : 2].Value;
                    string path = local ? Existing(Path.GetDirectoryName(source), name) : null;
                    if (!engineIncludes && local && path == null) path = Existing(pluginRoot, name);
                    if ((!engineIncludes || !local) && path == null) path = Existing(gameRoot, name);
                    if (!engineIncludes && path == null) path = Existing(pluginRoot, name);
                    // Vanilla includes contain inactive C++ headers that are absent from the
                    // shipped shader tree. Record misses: creating/removing a dependency changes
                    // the key, and an active missing dependency still fails the real compiler.
                    recipe.Write(path != null);
                    if (path != null && !HashSource(path, pluginRoot, gameRoot, engineIncludes, recipe, seen, depth + 1))
                        return false;
                }
                return true;
            }
        }

        static string Existing(string root, string name)
        {
            if (string.IsNullOrEmpty(root)) return null;
            string path = Path.GetFullPath(Path.Combine(root, name.Replace('\\', Path.DirectorySeparatorChar)));
            return File.Exists(path) ? path : null;
        }

        internal bool ContainsKey(string key)
        {
            if (key == null || key.Length != KeyLength) return false;
            try { return File.Exists(Path.Combine(_directory, key + ".dxbc")); }
            catch (Exception ex) when (IsFileError(ex)) { return false; }
        }

        internal byte[] Read(string key)
        {
            if (key == null || key.Length != KeyLength) return null;
            try
            {
                string path = Path.Combine(_directory, key + ".dxbc");
                if (!File.Exists(path)) return null;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new BinaryReader(file))
                {
                    if (file.Length < HeaderSize + 32 || file.Length > HeaderSize + MaxBytecodeSize ||
                        reader.ReadUInt32() != CacheVersion) return null;
                    int length = reader.ReadInt32();
                    if (length != file.Length - HeaderSize) return null;
                    for (int i = 0; i < KeyLength; i++)
                        if (reader.ReadByte() != key[i]) return null;
                    byte[] expected = reader.ReadBytes(DigestSize);
                    byte[] bytes = reader.ReadBytes(length);
                    if (expected.Length != DigestSize || bytes.Length != length || !IsDxbc(bytes)) return null;
                    using (var sha = SHA256.Create())
                    {
                        byte[] actual = sha.ComputeHash(bytes);
                        for (int i = 0; i < DigestSize; i++)
                            if (expected[i] != actual[i]) return null;
                    }
                    return bytes;
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { return null; }
        }

        internal void Write(string key, byte[] bytes)
        {
            if (key == null || key.Length != KeyLength || !IsDxbc(bytes) || bytes.Length > MaxBytecodeSize) return;
            string temp = null;
            try
            {
                Directory.CreateDirectory(_directory);
                string path = Path.Combine(_directory, key + ".dxbc");
                // Content-addressed key: avoid overwriting an already-valid entry (reduces AV/concurrent lock churn).
                if (File.Exists(path) && Read(key) != null) return;
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(file))
                using (var sha = SHA256.Create())
                {
                    writer.Write(CacheVersion);
                    writer.Write(bytes.Length);
                    for (int i = 0; i < KeyLength; i++) writer.Write((byte)key[i]);
                    writer.Write(sha.ComputeHash(bytes));
                    writer.Write(bytes);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                temp = null;
            }
            catch (Exception ex) when (IsFileError(ex)) { }
            finally
            {
                if (temp != null)
                    try { File.Delete(temp); } catch (Exception ex) when (IsFileError(ex)) { }
            }
        }

        static bool IsDxbc(byte[] bytes)
        {
            return bytes != null && bytes.Length >= 32 && BitConverter.ToUInt32(bytes, 0) == Dxbc &&
                BitConverter.ToUInt32(bytes, 24) == bytes.Length;
        }

        static bool IsFileError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                ex is ArgumentException || ex is NotSupportedException;
        }
    }
}
