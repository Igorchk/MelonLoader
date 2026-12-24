#if OSX && ARM64
using System;
using System.IO;

namespace MelonLoader.Il2CppAssemblyGenerator
{
    // Il2CppInterop's generator marks obfuscated methods it can't prove are called with _PDM, using a caller graph it
    // builds with its x86-only xref scanner (Pass16ScanMethodRefs). On ARM64 code that scanner finds no calls, so
    // nearly every obfuscated method gets _PDM and the names no longer match the ones mods built on Windows use.
    // Generating from the x86_64 slice of the same universal GameAssembly gives those names back. Methods are bound at
    // runtime by metadata token, and global-metadata.dat is shared by both slices, so the result fits the ARM64 game.
    internal static class MacOSX86Slice
    {
        internal const string FileName = "GameAssembly.x86_64.dylib";

        private const uint MH_MAGIC_64 = 0xFEEDFACF;
        private const uint FAT_MAGIC = 0xCAFEBABE;
        private const uint FAT_MAGIC_64 = 0xCAFEBABF;
        private const int CPU_TYPE_X86_64 = 0x01000007;
        private const uint MaxFatArchs = 64;

        // True for a thin 64-bit Mach-O whose CPU type is x86_64
        internal static bool IsThinX86_64(string path)
        {
            using var file = File.OpenRead(path);
            Span<byte> header = stackalloc byte[8];
            if (file.Read(header) != header.Length)
                return false;
            return ReadUInt32LittleEndian(header) == MH_MAGIC_64
                && (int)ReadUInt32LittleEndian(header.Slice(4)) == CPU_TYPE_X86_64;
        }

        // Finds the x86_64 slice in a universal (fat) Mach-O. False with a reason if the file isn't universal or has none
        internal static bool TryFindX86_64Slice(Stream universal, out long offset, out long size, out string reason)
        {
            offset = 0;
            size = 0;
            long length = universal.Length;

            if (length < 8)
            {
                reason = "it is too small to be a Mach-O file";
                return false;
            }

            universal.Position = 0;
            uint magic = ReadUInt32BigEndian(universal);
            if (magic != FAT_MAGIC && magic != FAT_MAGIC_64)
            {
                reason = "it isn't a universal binary";
                return false;
            }

            bool is64 = magic == FAT_MAGIC_64;
            uint archCount = ReadUInt32BigEndian(universal);
            if (archCount == 0 || archCount > MaxFatArchs)
            {
                reason = $"its universal header lists {archCount} architectures";
                return false;
            }

            if (8 + archCount * (is64 ? 32L : 20L) > length)
            {
                reason = "its universal header runs past the end of the file";
                return false;
            }

            for (uint i = 0; i < archCount; i++)
            {
                // fat_arch: cputype, cpusubtype, offset, size, align; fat_arch_64 widens offset and size and adds reserved
                int cpuType = (int)ReadUInt32BigEndian(universal);
                ReadUInt32BigEndian(universal);
                long archOffset = is64 ? (long)ReadUInt64BigEndian(universal) : ReadUInt32BigEndian(universal);
                long archSize = is64 ? (long)ReadUInt64BigEndian(universal) : ReadUInt32BigEndian(universal);
                ReadUInt32BigEndian(universal);
                if (is64)
                    ReadUInt32BigEndian(universal);

                if (cpuType != CPU_TYPE_X86_64)
                    continue;

                if (archOffset < 0 || archSize <= 0 || archOffset > length || archSize > length - archOffset)
                {
                    reason = $"its x86_64 slice (offset {archOffset}, size {archSize}) runs past the end of the file";
                    return false;
                }

                offset = archOffset;
                size = archSize;
                reason = null;
                return true;
            }

            reason = "it has no x86_64 slice";
            return false;
        }

        // Writes the x86_64 slice of a universal Mach-O to outputPath, through a temporary file so a partial write never
        // leaves a file that looks valid
        internal static bool TryExtractX86_64Slice(string universalPath, string outputPath, out string reason)
        {
            using (var universal = File.OpenRead(universalPath))
            {
                if (!TryFindX86_64Slice(universal, out long offset, out long size, out reason))
                    return false;

                string tempPath = outputPath + ".tmp";
                using (var output = File.Create(tempPath))
                {
                    universal.Position = offset;
                    byte[] buffer = new byte[1 << 20];
                    long remaining = size;
                    while (remaining > 0)
                    {
                        int read = universal.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (read <= 0)
                        {
                            reason = "the file ended before the end of its x86_64 slice";
                            output.Dispose();
                            File.Delete(tempPath);
                            return false;
                        }
                        output.Write(buffer, 0, read);
                        remaining -= read;
                    }
                }

                File.Move(tempPath, outputPath, true);
            }

            if (!IsThinX86_64(outputPath))
            {
                reason = "the extracted slice isn't a 64-bit x86_64 Mach-O";
                File.Delete(outputPath);
                return false;
            }

            reason = null;
            return true;
        }

        private static uint ReadUInt32LittleEndian(ReadOnlySpan<byte> bytes)
            => (uint)(bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24));

        private static uint ReadUInt32BigEndian(Stream stream)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (stream.Read(bytes) != bytes.Length)
                throw new EndOfStreamException();
            return (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
        }

        private static ulong ReadUInt64BigEndian(Stream stream)
            => ((ulong)ReadUInt32BigEndian(stream) << 32) | ReadUInt32BigEndian(stream);
    }
}
#endif
