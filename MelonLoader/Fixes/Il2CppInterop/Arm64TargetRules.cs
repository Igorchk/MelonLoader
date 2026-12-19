#if NET6_0_OR_GREATER && OSX && ARM64

using System;
using System.Text;
using Kind = MelonLoader.Fixes.Il2CppInterop.Arm64JumpTargets.Kind;

namespace MelonLoader.Fixes.Il2CppInterop
{
    // Per-target lookups for the functions Il2CppInterop's class injection hooks, for a stripped ARM64 GameAssembly
    // where the symbol hooks fix finds nothing. Il2CppInterop's own walks pick call indexes tuned for x86 codegen,
    // which land on the wrong functions in ARM64 code, so each target has its own structural rule here. A rule
    // either returns a function start with room for a detour or fails with a reason; it never guesses.
    // All addresses are file (unslid) addresses.
    internal static class Arm64TargetRules
    {
        internal const int MinFunctionSize = 16;
        private const int MaxThunkHops = 3;
        private const int InstructionSize = 4;
        private const int WrapperPrologueInstructions = 8;
        private const int MaxAddX1Distance = 3;

        internal readonly struct Result
        {
            public readonly ulong Address;
            public readonly string Rule;
            public readonly string Failure;

            private Result(ulong address, string rule, string failure)
            {
                Address = address;
                Rule = rule;
                Failure = failure;
            }

            public bool Succeeded => Failure == null;

            public static Result Ok(ulong address, string rule) => new(address, rule, null);
            public static Result Fail(string failure) => new(0, null, failure);
        }

        // Code bytes plus the sorted LC_FUNCTION_STARTS entries that bound each function
        internal sealed class Code
        {
            private readonly Func<ulong, byte> _readByte;
            private readonly ulong[] _functionStarts;

            public Code(Func<ulong, byte> readByte, ulong[] sortedFunctionStarts)
            {
                _readByte = readByte ?? throw new ArgumentNullException(nameof(readByte));
                _functionStarts = sortedFunctionStarts ?? throw new ArgumentNullException(nameof(sortedFunctionStarts));
            }

            public uint Read(ulong address)
            {
                return _readByte(address)
                    | ((uint)_readByte(address + 1) << 8)
                    | ((uint)_readByte(address + 2) << 16)
                    | ((uint)_readByte(address + 3) << 24);
            }

            public Kind Classify(ulong address, out ulong target) => Arm64JumpTargets.Classify(Read(address), address, out target);

            public bool IsFunctionStart(ulong address) => Array.BinarySearch(_functionStarts, address) >= 0;

            // Bytes from a function start to the next one, or -1 if the address isn't a function start or is the last one
            public long FunctionSize(ulong address)
            {
                int index = Array.BinarySearch(_functionStarts, address);
                if (index < 0 || index + 1 >= _functionStarts.Length)
                    return -1;
                return (long)(_functionStarts[index + 1] - address);
            }

            public bool TryGetPrecedingFunctionStart(ulong address, out ulong start)
            {
                int index = Array.BinarySearch(_functionStarts, address);
                if (index < 0)
                    index = ~index;
                start = index > 0 ? _functionStarts[index - 1] : 0;
                return index > 0;
            }
        }

        // il2cpp_class_from_name -> Class::FromName
        internal static Result ClassFromName(Code code, ulong export) => ExportForwarderRule(code, export);

        // il2cpp_class_from_il2cpp_type -> Class::FromIl2CppType
        internal static Result ClassFromIl2CppType(Code code, ulong export) => ExportForwarderRule(code, export);

        internal const string FieldStaticGetValueExport = "il2cpp_field_static_get_value";

        // il2cpp_field_static_get_value -> Field::StaticGetValue -> Field::StaticGetValueInternal, whose call to
        // Class::GetFieldDefaultValue(field, &type) is the first bl that, within the 3 instructions before it, gets
        // x1 pointed at a stack slot and x0 set from the register StaticGetValueInternal saved its own x0 (the field)
        // in. That call may go through a one-instruction thunk, which is followed
        internal static Result ClassGetFieldDefaultValue(Code code, string exportName, ulong export)
        {
            if (exportName != FieldStaticGetValueExport)
                return Result.Fail($"this rule only starts from {FieldStaticGetValueExport}, not {exportName}");

            var path = new StringBuilder($"export 0x{export:X}");
            ulong function = export;
            for (int hop = 0; hop < MaxThunkHops && TryGetForwarderTarget(code, function, out ulong next, out _); hop++)
            {
                path.Append($" -> b 0x{next:X}");
                function = next;
            }

            long size = code.FunctionSize(function);
            if (size < 0)
                return Result.Fail($"{path}: 0x{function:X} is not a function start");

            // Where each register first got a copy of the function's incoming x0, from `mov xN, x0`
            var fieldCopies = new ulong?[32];
            for (ulong pc = function; pc < function + (ulong)size; pc += InstructionSize)
            {
                uint instruction = code.Read(pc);
                if (IsMovRegister64(instruction, out uint rd, out uint rm) && rm == 0 && rd != 0)
                    fieldCopies[rd] ??= pc;

                if (Arm64JumpTargets.Classify(instruction, pc, out ulong target) != Kind.Call)
                    continue;

                ulong addX1 = 0, movX0 = 0;
                uint fieldRegister = 0;
                for (int back = 1; back <= MaxAddX1Distance; back++)
                {
                    ulong previous = pc - (ulong)(back * InstructionSize);
                    if (previous < function)
                        break;
                    uint previousInstruction = code.Read(previous);
                    if (addX1 == 0 && IsAddImmediate64(previousInstruction, rd: 1, rn: 31))
                        addX1 = previous;
                    if (movX0 == 0 && IsMovRegister64(previousInstruction, out uint movRd, out uint movRm) && movRd == 0 && fieldCopies[movRm] < previous)
                    {
                        movX0 = previous;
                        fieldRegister = movRm;
                    }
                }

                if (addX1 == 0 || movX0 == 0)
                    continue;

                ulong final = FollowThunks(code, target, out int hops);
                return Validate(code, final,
                    $"{path} -> bl 0x{target:X} at 0x{pc:X} after add x1, sp at 0x{addX1:X} and mov x0, x{fieldRegister} at 0x{movX0:X} -> FollowThunks ({hops} hops) 0x{final:X}");
            }

            return Result.Fail($"{path}: no bl preceded within {MaxAddX1Distance} instructions by both add x1, sp, #imm and mov x0 from a saved copy of x0 in 0x{function:X} ({size} bytes)");
        }

        // il2cpp_object_get_virtual_method -> GetVirtualMethod, whose tail call goes to GetGenericVirtualMethod. That
        // builds an Il2CppGenericMethod on the stack and calls the 1-parameter GenericMethod::GetMethod; the 3-parameter
        // overload the Unity 6 hook detours is the small wrapper placed right before it, which builds the same struct
        // from x0, x1 and x2 and calls it
        internal static Result GenericMethodGetMethodUnity6(Code code, ulong export)
        {
            ulong getVirtualMethod = FollowThunks(code, export, out int hops);
            var path = new StringBuilder($"export 0x{export:X} -> FollowThunks ({hops} hops) 0x{getVirtualMethod:X}");

            long size = code.FunctionSize(getVirtualMethod);
            if (size < 0)
                return Result.Fail($"{path}: 0x{getVirtualMethod:X} is not a function start");

            ulong? getGenericVirtualMethod = null;
            ulong tailCallSite = 0;
            for (ulong pc = getVirtualMethod; pc < getVirtualMethod + (ulong)size; pc += InstructionSize)
            {
                if (code.Classify(pc, out ulong target) != Kind.Branch)
                    continue;
                bool inFunction = target >= getVirtualMethod && target < getVirtualMethod + (ulong)size;
                if (!inFunction && code.IsFunctionStart(target))
                {
                    getGenericVirtualMethod = target;
                    tailCallSite = pc;
                }
            }
            if (getGenericVirtualMethod == null)
                return Result.Fail($"{path}: no b to another function start in 0x{getVirtualMethod:X} ({size} bytes)");
            path.Append($" -> last tail call b 0x{getGenericVirtualMethod:X} at 0x{tailCallSite:X}");

            long genericSize = code.FunctionSize(getGenericVirtualMethod.Value);
            ulong? oneParamGetMethod = null;
            for (ulong pc = getGenericVirtualMethod.Value; genericSize > 0 && pc < getGenericVirtualMethod.Value + (ulong)genericSize; pc += InstructionSize)
            {
                if (code.Classify(pc, out ulong target) == Kind.Call)
                {
                    oneParamGetMethod = target;
                    break;
                }
            }
            if (oneParamGetMethod == null)
                return Result.Fail($"{path}: no bl in 0x{getGenericVirtualMethod:X} ({genericSize} bytes)");
            path.Append($" -> first bl 0x{oneParamGetMethod:X}");

            if (!code.TryGetPrecedingFunctionStart(oneParamGetMethod.Value, out ulong wrapper))
                return Result.Fail($"{path}: no function start before 0x{oneParamGetMethod:X}");
            path.Append($" -> preceding function 0x{wrapper:X}");

            long wrapperSize = code.FunctionSize(wrapper);
            long checkedInstructions = Math.Min(WrapperPrologueInstructions, Math.Max(wrapperSize, 0) / InstructionSize);
            bool storesX0X1 = false, storesX2 = false, pointsX0AtStack = false, callsOneParam = false;
            for (long i = 0; i < checkedInstructions; i++)
            {
                ulong pc = wrapper + (ulong)(i * InstructionSize);
                uint instruction = code.Read(pc);
                storesX0X1 |= IsStpSignedOffset64(instruction, rt: 0, rt2: 1, rn: 31);
                storesX2 |= IsStrUnsignedOffset64(instruction, rt: 2, rn: 31);
                pointsX0AtStack |= IsAddImmediate64(instruction, rd: 0, rn: 31);
                callsOneParam |= Arm64JumpTargets.Classify(instruction, pc, out ulong target) == Kind.Call && target == oneParamGetMethod.Value;
            }

            if (!(storesX0X1 && storesX2 && pointsX0AtStack && callsOneParam))
            {
                var missing = new StringBuilder();
                if (!storesX0X1) missing.Append(" stp x0, x1, [sp, #imm];");
                if (!storesX2) missing.Append(" str x2, [sp, #imm];");
                if (!pointsX0AtStack) missing.Append(" add x0, sp, #imm;");
                if (!callsOneParam) missing.Append($" bl 0x{oneParamGetMethod:X};");
                return Result.Fail($"{path}: 0x{wrapper:X} lacks, in its first {checkedInstructions} instructions:{missing.ToString().TrimEnd(';')}");
            }

            return Validate(code, wrapper, path.ToString());
        }

        // The export must be straight-line code ending in one b to a function start; its target is then followed
        // through any further one-instruction thunks
        private static Result ExportForwarderRule(Code code, ulong export)
        {
            if (!TryGetForwarderTarget(code, export, out ulong target, out string reason))
                return Result.Fail($"export 0x{export:X} {reason}");

            ulong final = FollowThunks(code, target, out int hops);
            return Validate(code, final, $"export 0x{export:X} -> b 0x{target:X} -> FollowThunks ({hops} hops) 0x{final:X}");
        }

        // Follows functions that are exactly one b, up to MaxThunkHops times
        internal static ulong FollowThunks(Code code, ulong address, out int hops)
        {
            for (hops = 0; hops < MaxThunkHops; hops++)
            {
                if (code.Classify(address, out ulong target) != Kind.Branch || !code.IsFunctionStart(address + InstructionSize))
                    break;
                address = target;
            }
            return address;
        }

        // A function (bounded by function starts) with no control flow except a final b to a function start
        private static bool TryGetForwarderTarget(Code code, ulong function, out ulong target, out string reason)
        {
            target = 0;
            long size = code.FunctionSize(function);
            if (size < InstructionSize)
            {
                reason = "is not a function start";
                return false;
            }

            ulong last = function + (ulong)size - InstructionSize;
            for (ulong pc = function; pc < last; pc += InstructionSize)
            {
                if (code.Classify(pc, out _) != Kind.Next)
                {
                    reason = $"has control flow at 0x{pc:X} before its last instruction, so it isn't a forwarder";
                    return false;
                }
            }

            if (code.Classify(last, out target) != Kind.Branch)
            {
                reason = $"doesn't end in a b (last instruction 0x{code.Read(last):X8} at 0x{last:X})";
                return false;
            }

            if (!code.IsFunctionStart(target))
            {
                reason = $"ends in b 0x{target:X}, which isn't a function start";
                return false;
            }

            reason = null;
            return true;
        }

        private static Result Validate(Code code, ulong address, string rule)
        {
            if (!code.IsFunctionStart(address))
                return Result.Fail($"{rule}: 0x{address:X} is not a function start");

            long size = code.FunctionSize(address);
            if (size < MinFunctionSize)
                return Result.Fail($"{rule}: 0x{address:X} is a {size}-byte function, a detour needs {MinFunctionSize}");

            return Result.Ok(address, rule);
        }

        // ADD (immediate), 64-bit: 1 0 0 100010 sh imm12 Rn Rd
        private static bool IsAddImmediate64(uint instruction, uint rd, uint rn)
            => (instruction & 0xFF8003FF) == (0x91000000 | (rn << 5) | rd);

        // MOV (register), 64-bit, an alias of ORR Xd, XZR, Xm with no shift
        private static bool IsMovRegister64(uint instruction, out uint rd, out uint rm)
        {
            rd = instruction & 0x1F;
            rm = (instruction >> 16) & 0x1F;
            return (instruction & 0xFFE0FFE0) == 0xAA0003E0;
        }

        // STP (signed offset), 64-bit: 10 101 0 010 0 imm7 Rt2 Rn Rt
        private static bool IsStpSignedOffset64(uint instruction, uint rt, uint rt2, uint rn)
            => (instruction & 0xFFC07FFF) == (0xA9000000 | (rt2 << 10) | (rn << 5) | rt);

        // STR (immediate, unsigned offset), 64-bit: 11 111 0 01 00 imm12 Rn Rt
        private static bool IsStrUnsignedOffset64(uint instruction, uint rt, uint rn)
            => (instruction & 0xFFC003FF) == (0xF9000000 | (rn << 5) | rt);
    }
}

#endif
