#if NET6_0_OR_GREATER && OSX && ARM64

using System;
using System.Collections.Generic;

namespace MelonLoader.Fixes.Il2CppInterop
{
    // ARM64 counterpart of Il2CppInterop's XrefScannerLowLevel.JumpTargets, which decodes x86 with Iced.
    // Same contract: BL and B targets are yielded, conditional and register branches are not, the walk stops
    // at RET (unless ignoreRetn), at BRK/UDF padding, after a B that is the first control flow instruction,
    // or once the same 1000-byte window XrefScanner.DecoderForAddress gives the x86 decoder is used up
    internal static class Arm64JumpTargets
    {
        internal const int MaxScanBytes = 1000;
        private const int InstructionSize = 4;

        internal enum Kind
        {
            Next,
            Call,
            Branch,
            ConditionalBranch,
            IndirectBranch,
            Return,
            Padding,
        }

        internal static IEnumerable<IntPtr> Scan(IntPtr codeStart, Func<ulong, byte> readByte, bool ignoreRetn = false)
        {
            // Same eager check as XrefScanner.DecoderForAddress
            if (codeStart == IntPtr.Zero)
                throw new NullReferenceException(nameof(codeStart));
            if (readByte == null)
                throw new ArgumentNullException(nameof(readByte));

            return ScanImpl((ulong)(long)codeStart, readByte, ignoreRetn);
        }

        private static IEnumerable<IntPtr> ScanImpl(ulong codeStart, Func<ulong, byte> readByte, bool ignoreRetn)
        {
            var firstFlowControl = true;

            for (var offset = 0; offset + InstructionSize <= MaxScanBytes; offset += InstructionSize)
            {
                ulong address = codeStart + (ulong)offset;
                uint instruction = ReadInstruction(readByte, address);
                Kind kind = Classify(instruction, address, out ulong target);

                if (kind == Kind.Padding)
                    yield break;

                if (kind == Kind.Return && !ignoreRetn)
                    yield break;

                if (kind == Kind.Call || kind == Kind.Branch)
                {
                    yield return (IntPtr)(long)target;
                    if (firstFlowControl && kind == Kind.Branch)
                        yield break;
                }

                if (kind != Kind.Next)
                    firstFlowControl = false;
            }
        }

        private static uint ReadInstruction(Func<ulong, byte> readByte, ulong address)
        {
            return readByte(address)
                | ((uint)readByte(address + 1) << 8)
                | ((uint)readByte(address + 2) << 16)
                | ((uint)readByte(address + 3) << 24);
        }

        internal static Kind Classify(uint instruction, ulong address, out ulong target)
        {
            target = 0;

            // BL imm26
            if ((instruction & 0xFC000000) == 0x94000000)
            {
                target = BranchImm26Target(instruction, address);
                return Kind.Call;
            }

            // B imm26
            if ((instruction & 0xFC000000) == 0x14000000)
            {
                target = BranchImm26Target(instruction, address);
                return Kind.Branch;
            }

            // B.cond, CBZ/CBNZ, TBZ/TBNZ
            if ((instruction & 0xFF000010) == 0x54000000
                || (instruction & 0x7E000000) == 0x34000000
                || (instruction & 0x7E000000) == 0x36000000)
                return Kind.ConditionalBranch;

            // RET Xn (plain RET is RET X30)
            if ((instruction & 0xFFFFFC1F) == 0xD65F0000)
                return Kind.Return;

            // BR Xn, BLR Xn
            if ((instruction & 0xFFFFFC1F) == 0xD61F0000
                || (instruction & 0xFFFFFC1F) == 0xD63F0000)
                return Kind.IndirectBranch;

            // BRK #imm16, UDF #imm16
            if ((instruction & 0xFFE0001F) == 0xD4200000
                || (instruction & 0xFFFF0000) == 0)
                return Kind.Padding;

            return Kind.Next;
        }

        private static ulong BranchImm26Target(uint instruction, ulong address)
        {
            long offset = ((int)(instruction << 6) >> 6) * (long)InstructionSize;
            return unchecked(address + (ulong)offset);
        }
    }
}

#endif
