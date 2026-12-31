// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using CppAst.CodeGen.CSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CppAst.CodeGen.Tests;

public class ConverterBitfieldTests
{
    [Test]
    public void EnumWithTypedefStorageCompilesAsFirstBitfield()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile("""
            typedef unsigned int Storage;
            enum Format : Storage { Empty, Full };
            struct Header { Format format : 2; };
            """);
        GeneratedCodeTestHelper.AssertContainsAll(text, "private uint __bitfield__0;");
        using var compiled = CompiledGeneratedAssembly.Compile(text, checkOverflow: true);
        var type = compiled.GetType("LibNative.libnative+Header");
        var instance = Activator.CreateInstance(type)!;
        var format = type.GetProperty("format")!;
        format.SetValue(instance, Enum.ToObject(format.PropertyType, 1));
        Assert.AreEqual(1u, GetPrivateField<uint>(type, instance, "__bitfield__0"));
    }

    [Test]
    public void UnsignedIntBitfieldSetterHasCorrectPrecedenceAndMask()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile(@"
struct UnsignedIntBits
{
    unsigned int low : 3;
    unsigned int mid : 5;
    unsigned int high : 24;
    unsigned int nextUnit : 7;
};
");

        GeneratedCodeTestHelper.AssertContainsAll(text,
            "private uint __bitfield__0;",
            "return unchecked((uint)((__bitfield__0 >> 0) & 0b111));",
            "__bitfield__0 = (__bitfield__0 & unchecked((uint)0b11111111111111111111111111111000)) | ((((uint)value) & unchecked((uint)0b111)) << 0);",
            "return unchecked((uint)((__bitfield__0 >> 3) & 0b11111));",
            "__bitfield__0 = (__bitfield__0 & unchecked((uint)0b11111111111111111111111100000111)) | ((((uint)value) & unchecked((uint)0b11111)) << 3);",
            "return unchecked((uint)((__bitfield__0 >> 8) & 0b111111111111111111111111));",
            "__bitfield__0 = (__bitfield__0 & unchecked((uint)0b00000000000000000000000011111111)) | ((((uint)value) & unchecked((uint)0b111111111111111111111111)) << 8);",
            "private uint __bitfield__4;",
            "return unchecked((uint)((__bitfield__4 >> 0) & 0b1111111));",
            "__bitfield__4 = (__bitfield__4 & unchecked((uint)0b11111111111111111111111110000000)) | ((((uint)value) & unchecked((uint)0b1111111)) << 0);");

        // Ensure the broken precedence form `(((uint)value) & (unchecked((uint)0b...)) << N)` is never emitted
        GeneratedCodeTestHelper.AssertDoesNotContainAny(text,
            "& (unchecked((uint)");
    }

    [Test]
    public void UnsignedIntBitfieldsRoundTripAtRuntime()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile(@"
struct UnsignedIntBits
{
    unsigned int low : 3;
    unsigned int mid : 5;
    unsigned int high : 23;
    unsigned int top : 1;
    unsigned int secondA : 10;
    unsigned int secondB : 22;
    unsigned int full : 32;
};
");

        using var compiled = CompiledGeneratedAssembly.Compile(text);
        var type = compiled.GetType("LibNative.libnative+UnsignedIntBits");
        var instance = Activator.CreateInstance(type)!;

        // Write non-zero offset fields first to verify writes aren't discarded or shifted wrong
        SetProp(type, ref instance, "mid", 0b10101u);
        Assert.AreEqual(0u, GetProp<uint>(type, instance, "low"));
        Assert.AreEqual(0b10101u, GetProp<uint>(type, instance, "mid"));
        Assert.AreEqual(0u, GetProp<uint>(type, instance, "high"));
        Assert.AreEqual(0u, GetProp<uint>(type, instance, "top"));

        // Write all fields in first 32-bit unit
        SetProp(type, ref instance, "low", 0b110u);
        SetProp(type, ref instance, "high", 0x5A5A5Au);
        SetProp(type, ref instance, "top", 1u);

        Assert.AreEqual(0b110u, GetProp<uint>(type, instance, "low"));
        Assert.AreEqual(0b10101u, GetProp<uint>(type, instance, "mid"));
        Assert.AreEqual(0x5A5A5Au, GetProp<uint>(type, instance, "high"));
        Assert.AreEqual(1u, GetProp<uint>(type, instance, "top"));

        uint expectedRaw0 = (0b110u << 0) | (0b10101u << 3) | (0x5A5A5Au << 8) | (1u << 31);
        Assert.AreEqual(expectedRaw0, GetPrivateField<uint>(type, instance, "__bitfield__0"));

        // Overflowing input values must be masked and never clobber sibling fields
        SetProp(type, ref instance, "mid", 0xFFFF_FFFFu);
        Assert.AreEqual(0b110u, GetProp<uint>(type, instance, "low"));
        Assert.AreEqual(0b11111u, GetProp<uint>(type, instance, "mid"));
        Assert.AreEqual(0x5A5A5Au, GetProp<uint>(type, instance, "high"));
        Assert.AreEqual(1u, GetProp<uint>(type, instance, "top"));

        // Clearing one field must preserve sibling fields
        SetProp(type, ref instance, "mid", 0u);
        Assert.AreEqual(0b110u, GetProp<uint>(type, instance, "low"));
        Assert.AreEqual(0u, GetProp<uint>(type, instance, "mid"));
        Assert.AreEqual(0x5A5A5Au, GetProp<uint>(type, instance, "high"));
        Assert.AreEqual(1u, GetProp<uint>(type, instance, "top"));

        // Verify second 32-bit storage unit and full 32-bit bitfield
        SetProp(type, ref instance, "secondA", 0x2AAu);
        SetProp(type, ref instance, "secondB", 0x355555u);
        SetProp(type, ref instance, "full", 0xDEAD_BEEFu);

        Assert.AreEqual(0x2AAu, GetProp<uint>(type, instance, "secondA"));
        Assert.AreEqual(0x355555u, GetProp<uint>(type, instance, "secondB"));
        Assert.AreEqual(0xDEAD_BEEFu, GetProp<uint>(type, instance, "full"));
    }

    [Test]
    public void NarrowStorageBitfieldsByteUShortAndShortCompileAndRoundTrip()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile(@"
struct NarrowBits
{
    unsigned char b0 : 3;
    unsigned char b1 : 4;
    unsigned char b2 : 1;

    unsigned short u0 : 5;
    unsigned short u1 : 6;
    unsigned short u2 : 5;

    short s0 : 4;
    short s1 : 12;
};
");

        using var compiled = CompiledGeneratedAssembly.Compile(text, checkOverflow: true);
        var type = compiled.GetType("LibNative.libnative+NarrowBits");
        var instance = Activator.CreateInstance(type)!;

        // unsigned char (byte)
        SetProp(type, ref instance, "b0", (byte)5);
        SetProp(type, ref instance, "b1", (byte)13);
        SetProp(type, ref instance, "b2", (byte)1);
        Assert.AreEqual((byte)5, GetProp<byte>(type, instance, "b0"));
        Assert.AreEqual((byte)13, GetProp<byte>(type, instance, "b1"));
        Assert.AreEqual((byte)1, GetProp<byte>(type, instance, "b2"));
        Assert.AreEqual((byte)((5 << 0) | (13 << 3) | (1 << 7)), GetPrivateField<byte>(type, instance, "__bitfield__0"));

        // unsigned short (ushort)
        SetProp(type, ref instance, "u0", (ushort)27);
        SetProp(type, ref instance, "u1", (ushort)53);
        SetProp(type, ref instance, "u2", (ushort)19);
        Assert.AreEqual((ushort)27, GetProp<ushort>(type, instance, "u0"));
        Assert.AreEqual((ushort)53, GetProp<ushort>(type, instance, "u1"));
        Assert.AreEqual((ushort)19, GetProp<ushort>(type, instance, "u2"));

        // signed short (sign-extension)
        SetProp(type, ref instance, "s0", (short)-8);
        SetProp(type, ref instance, "s1", (short)-1234);
        Assert.AreEqual((short)-8, GetProp<short>(type, instance, "s0"));
        Assert.AreEqual((short)-1234, GetProp<short>(type, instance, "s1"));

        SetProp(type, ref instance, "s0", (short)7);
        SetProp(type, ref instance, "s1", (short)2047);
        Assert.AreEqual((short)7, GetProp<short>(type, instance, "s0"));
        Assert.AreEqual((short)2047, GetProp<short>(type, instance, "s1"));
    }

    [Test]
    public void SignedBitfieldsSignExtendAndRoundTripAcrossAllWidths()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile(@"
struct SignedBits
{
    signed char c0 : 4;
    signed char c1 : 4;

    int i0 : 1;
    int i1 : 5;
    int i2 : 10;
    int i3 : 16;

    int fullInt : 32;

    long long l0 : 40;
    long long l1 : 24;
    long long fullLong : 64;
};
", options => options.CharAsByte = false);

        using var compiled = CompiledGeneratedAssembly.Compile(text, checkOverflow: true);
        var type = compiled.GetType("LibNative.libnative+SignedBits");
        var instance = Activator.CreateInstance(type)!;

        // signed char (sbyte)
        SetProp(type, ref instance, "c0", (sbyte)-1);
        SetProp(type, ref instance, "c1", (sbyte)-8);
        Assert.AreEqual((sbyte)-1, GetProp<sbyte>(type, instance, "c0"));
        Assert.AreEqual((sbyte)-8, GetProp<sbyte>(type, instance, "c1"));
        SetProp(type, ref instance, "c0", (sbyte)7);
        Assert.AreEqual((sbyte)7, GetProp<sbyte>(type, instance, "c0"));
        Assert.AreEqual((sbyte)-8, GetProp<sbyte>(type, instance, "c1"));

        // int (1-bit, 5-bit, 10-bit, 16-bit, 32-bit)
        SetProp(type, ref instance, "i0", -1);
        SetProp(type, ref instance, "i1", -16);
        SetProp(type, ref instance, "i2", -512);
        SetProp(type, ref instance, "i3", -32768);
        SetProp(type, ref instance, "fullInt", int.MinValue);

        Assert.AreEqual(-1, GetProp<int>(type, instance, "i0"));
        Assert.AreEqual(-16, GetProp<int>(type, instance, "i1"));
        Assert.AreEqual(-512, GetProp<int>(type, instance, "i2"));
        Assert.AreEqual(-32768, GetProp<int>(type, instance, "i3"));
        Assert.AreEqual(int.MinValue, GetProp<int>(type, instance, "fullInt"));

        SetProp(type, ref instance, "i0", 0);
        SetProp(type, ref instance, "i1", 15);
        SetProp(type, ref instance, "i2", 511);
        SetProp(type, ref instance, "i3", 32767);
        SetProp(type, ref instance, "fullInt", int.MaxValue);

        Assert.AreEqual(0, GetProp<int>(type, instance, "i0"));
        Assert.AreEqual(15, GetProp<int>(type, instance, "i1"));
        Assert.AreEqual(511, GetProp<int>(type, instance, "i2"));
        Assert.AreEqual(32767, GetProp<int>(type, instance, "i3"));
        Assert.AreEqual(int.MaxValue, GetProp<int>(type, instance, "fullInt"));

        // long long (40-bit, 24-bit at offset 40, full 64-bit)
        long min40 = -(1L << 39);
        long max40 = (1L << 39) - 1;
        long min24 = -(1L << 23);
        long max24 = (1L << 23) - 1;

        SetProp(type, ref instance, "l0", min40);
        SetProp(type, ref instance, "l1", -1L);
        SetProp(type, ref instance, "fullLong", long.MinValue);
        Assert.AreEqual(min40, GetProp<long>(type, instance, "l0"));
        Assert.AreEqual(-1L, GetProp<long>(type, instance, "l1"));
        Assert.AreEqual(long.MinValue, GetProp<long>(type, instance, "fullLong"));

        SetProp(type, ref instance, "l0", max40);
        SetProp(type, ref instance, "l1", min24);
        SetProp(type, ref instance, "fullLong", long.MaxValue);
        Assert.AreEqual(max40, GetProp<long>(type, instance, "l0"));
        Assert.AreEqual(min24, GetProp<long>(type, instance, "l1"));
        Assert.AreEqual(long.MaxValue, GetProp<long>(type, instance, "fullLong"));

        SetProp(type, ref instance, "l1", max24);
        Assert.AreEqual(max40, GetProp<long>(type, instance, "l0"));
        Assert.AreEqual(max24, GetProp<long>(type, instance, "l1"));
    }

    [Test]
    public void Unsigned64BitBitfieldsRoundTripAcross32BitBoundaryAndFullWidth()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile(@"
struct Bits64
{
    unsigned long long low : 20;
    unsigned long long cross32 : 24;
    unsigned long long high : 19;
    unsigned long long topBit : 1;
    unsigned long long full : 64;
};
");

        using var compiled = CompiledGeneratedAssembly.Compile(text, checkOverflow: true);
        var type = compiled.GetType("LibNative.libnative+Bits64");
        var instance = Activator.CreateInstance(type)!;

        SetProp(type, ref instance, "low", 0xABCDEUL);
        SetProp(type, ref instance, "cross32", 0xFEDCBAUL);
        SetProp(type, ref instance, "high", 0x54321UL);
        SetProp(type, ref instance, "topBit", 1UL);
        SetProp(type, ref instance, "full", 0x0123_4567_89AB_CDEFUL);

        Assert.AreEqual(0xABCDEUL, GetProp<ulong>(type, instance, "low"));
        Assert.AreEqual(0xFEDCBAUL, GetProp<ulong>(type, instance, "cross32"));
        Assert.AreEqual(0x54321UL, GetProp<ulong>(type, instance, "high"));
        Assert.AreEqual(1UL, GetProp<ulong>(type, instance, "topBit"));
        Assert.AreEqual(0x0123_4567_89AB_CDEFUL, GetProp<ulong>(type, instance, "full"));

        ulong expectedRaw0 = (0xABCDEUL << 0) | (0xFEDCBAUL << 20) | (0x54321UL << 44) | (1UL << 63);
        Assert.AreEqual(expectedRaw0, GetPrivateField<ulong>(type, instance, "__bitfield__0"));

        // Overwrite cross32 with all-ones and ensure neighbors are untouched
        SetProp(type, ref instance, "cross32", ulong.MaxValue);
        Assert.AreEqual(0xABCDEUL, GetProp<ulong>(type, instance, "low"));
        Assert.AreEqual(0xFFFFFFUL, GetProp<ulong>(type, instance, "cross32"));
        Assert.AreEqual(0x54321UL, GetProp<ulong>(type, instance, "high"));
        Assert.AreEqual(1UL, GetProp<ulong>(type, instance, "topBit"));

        // Clear topBit and verify bit 63 is 0 while high is untouched
        SetProp(type, ref instance, "topBit", 0UL);
        Assert.AreEqual(0UL, GetProp<ulong>(type, instance, "topBit"));
        Assert.AreEqual(0x54321UL, GetProp<ulong>(type, instance, "high"));
    }

    [Test]
    public void BoolEnumMixedSignednessAndUnnamedBitfieldsCompileAndRoundTrip()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile(@"
enum Mode
{
    MODE_ZERO = 0,
    MODE_ONE = 1,
    MODE_TWO = 2,
    MODE_THREE = 3
};

struct MiscBits
{
    bool flag0 : 1;
    bool flag1 : 1;
    bool flag2 : 1;

    unsigned int u : 3;
    int s : 5;
    unsigned int : 4;
    unsigned int afterPad : 4;
    unsigned int : 0;
    unsigned int nextUnit : 8;

    enum Mode mode : 2;
    unsigned int modeFlags : 6;
};
");

        using var compiled = CompiledGeneratedAssembly.Compile(text, checkOverflow: true);
        var type = compiled.GetType("LibNative.libnative+MiscBits");
        var modeType = compiled.GetType("LibNative.libnative+Mode");
        var instance = Activator.CreateInstance(type)!;

        // bool bitfields
        SetProp(type, ref instance, "flag1", true);
        Assert.AreEqual(false, GetProp<bool>(type, instance, "flag0"));
        Assert.AreEqual(true, GetProp<bool>(type, instance, "flag1"));
        Assert.AreEqual(false, GetProp<bool>(type, instance, "flag2"));

        SetProp(type, ref instance, "flag0", true);
        SetProp(type, ref instance, "flag2", true);
        SetProp(type, ref instance, "flag1", false);
        Assert.AreEqual(true, GetProp<bool>(type, instance, "flag0"));
        Assert.AreEqual(false, GetProp<bool>(type, instance, "flag1"));
        Assert.AreEqual(true, GetProp<bool>(type, instance, "flag2"));

        // mixed signed/unsigned + unnamed padding + zero-width alignment
        SetProp(type, ref instance, "u", 6u);
        SetProp(type, ref instance, "s", -11);
        SetProp(type, ref instance, "afterPad", 13u);
        SetProp(type, ref instance, "nextUnit", 0xA5u);

        Assert.AreEqual(6u, GetProp<uint>(type, instance, "u"));
        Assert.AreEqual(-11, GetProp<int>(type, instance, "s"));
        Assert.AreEqual(13u, GetProp<uint>(type, instance, "afterPad"));
        Assert.AreEqual(0xA5u, GetProp<uint>(type, instance, "nextUnit"));

        // enum bitfield
        var modeThree = Enum.Parse(modeType, "MODE_THREE");
        SetProp(type, ref instance, "mode", modeThree);
        SetProp(type, ref instance, "modeFlags", 0x2Au);
        Assert.AreEqual(modeThree, type.GetProperty("mode")!.GetValue(instance));
        Assert.AreEqual(0x2Au, GetProp<uint>(type, instance, "modeFlags"));
    }

    [Test]
    public void WrappedTypedefAndCrossSignednessBitfieldsCompileAndRoundTrip()
    {
        var text = GeneratedCodeTestHelper.GenerateSingleFile(@"
typedef unsigned char my_u8;
typedef signed char my_i8;
typedef unsigned short my_u16;
typedef short my_i16;
typedef unsigned int my_u32;
typedef int my_i32;

struct TypedefBits
{
    my_u8 a : 3;
    my_u8 b : 5;

    my_i8 c : 4;
    my_i8 d : 4;

    my_u16 e : 5;
    my_u16 f : 11;

    my_i16 g : 6;
    my_i16 h : 10;

    my_u32 i : 12;
    my_i32 j : 20;

    my_i32 k : 12;
    my_u32 l : 20;
};
", options =>
        {
            options.CharAsByte = false;
            options.TypedefCodeGenKind = CppTypedefCodeGenKind.Wrap;
        });

        using var compiled = CompiledGeneratedAssembly.Compile(text, checkOverflow: true);
        var type = compiled.GetType("LibNative.libnative+TypedefBits");
        var myU8 = compiled.GetType("LibNative.libnative+my_u8");
        var myI8 = compiled.GetType("LibNative.libnative+my_i8");
        var myU16 = compiled.GetType("LibNative.libnative+my_u16");
        var myI16 = compiled.GetType("LibNative.libnative+my_i16");
        var myU32 = compiled.GetType("LibNative.libnative+my_u32");
        var myI32 = compiled.GetType("LibNative.libnative+my_i32");
        var instance = Activator.CreateInstance(type)!;

        SetProp(type, ref instance, "a", Activator.CreateInstance(myU8, (byte)5)!);
        SetProp(type, ref instance, "b", Activator.CreateInstance(myU8, (byte)29)!);
        SetProp(type, ref instance, "c", Activator.CreateInstance(myI8, (sbyte)-7)!);
        SetProp(type, ref instance, "d", Activator.CreateInstance(myI8, (sbyte)6)!);
        SetProp(type, ref instance, "e", Activator.CreateInstance(myU16, (ushort)21)!);
        SetProp(type, ref instance, "f", Activator.CreateInstance(myU16, (ushort)1500)!);
        SetProp(type, ref instance, "g", Activator.CreateInstance(myI16, (short)-31)!);
        SetProp(type, ref instance, "h", Activator.CreateInstance(myI16, (short)-400)!);
        SetProp(type, ref instance, "i", Activator.CreateInstance(myU32, 0xABCu)!);
        SetProp(type, ref instance, "j", Activator.CreateInstance(myI32, -123456)!);
        SetProp(type, ref instance, "k", Activator.CreateInstance(myI32, -1234)!);
        SetProp(type, ref instance, "l", Activator.CreateInstance(myU32, 0xABCDEu)!);

        Assert.AreEqual((byte)5, GetProp<byte>(myU8, type.GetProperty("a")!.GetValue(instance)!, "Value"));
        Assert.AreEqual((byte)29, GetProp<byte>(myU8, type.GetProperty("b")!.GetValue(instance)!, "Value"));
        Assert.AreEqual((sbyte)-7, GetProp<sbyte>(myI8, type.GetProperty("c")!.GetValue(instance)!, "Value"));
        Assert.AreEqual((sbyte)6, GetProp<sbyte>(myI8, type.GetProperty("d")!.GetValue(instance)!, "Value"));
        Assert.AreEqual((ushort)21, GetProp<ushort>(myU16, type.GetProperty("e")!.GetValue(instance)!, "Value"));
        Assert.AreEqual((ushort)1500, GetProp<ushort>(myU16, type.GetProperty("f")!.GetValue(instance)!, "Value"));
        Assert.AreEqual((short)-31, GetProp<short>(myI16, type.GetProperty("g")!.GetValue(instance)!, "Value"));
        Assert.AreEqual((short)-400, GetProp<short>(myI16, type.GetProperty("h")!.GetValue(instance)!, "Value"));
        Assert.AreEqual(0xABCu, GetProp<uint>(myU32, type.GetProperty("i")!.GetValue(instance)!, "Value"));
        Assert.AreEqual(-123456, GetProp<int>(myI32, type.GetProperty("j")!.GetValue(instance)!, "Value"));
        Assert.AreEqual(-1234, GetProp<int>(myI32, type.GetProperty("k")!.GetValue(instance)!, "Value"));
        Assert.AreEqual(0xABCDEu, GetProp<uint>(myU32, type.GetProperty("l")!.GetValue(instance)!, "Value"));
    }

    private static T GetProp<T>(Type type, object instance, string propertyName)
    {
        var property = type.GetProperty(propertyName);
        Assert.NotNull(property, $"Property `{propertyName}` not found on `{type.FullName}`.");
        return (T)property!.GetValue(instance)!;
    }

    private static void SetProp(Type type, ref object instance, string propertyName, object value)
    {
        var property = type.GetProperty(propertyName);
        Assert.NotNull(property, $"Property `{propertyName}` not found on `{type.FullName}`.");
        property!.SetValue(instance, value);
    }

    private static T GetPrivateField<T>(Type type, object instance, string fieldName)
    {
        var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field, $"Private field `{fieldName}` not found on `{type.FullName}`.");
        return (T)field!.GetValue(instance)!;
    }

    private sealed class CompiledGeneratedAssembly : IDisposable
    {
        private readonly AssemblyLoadContext _loadContext;
        private readonly Assembly _assembly;

        private CompiledGeneratedAssembly(AssemblyLoadContext loadContext, Assembly assembly)
        {
            _loadContext = loadContext;
            _assembly = assembly;
        }

        public static CompiledGeneratedAssembly Compile(string source, bool checkOverflow = false)
        {
            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var references = GetMetadataReferences();
            var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                "GeneratedBitfieldTest_" + Guid.NewGuid().ToString("N"),
                new[] { syntaxTree },
                references,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true,
                    checkOverflow: checkOverflow));

            using var peStream = new MemoryStream();
            var emitResult = compilation.Emit(peStream);
            if (!emitResult.Success)
            {
                var errors = string.Join(
                    Environment.NewLine,
                    emitResult.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Select(d => d.ToString()));
                Assert.Fail($"Generated C# failed to compile:{Environment.NewLine}{errors}{Environment.NewLine}{Environment.NewLine}Source:{Environment.NewLine}{source}");
            }

            peStream.Position = 0;
            var loadContext = new AssemblyLoadContext("BitfieldTestContext_" + Guid.NewGuid().ToString("N"), isCollectible: true);
            var assembly = loadContext.LoadFromStream(peStream);
            return new CompiledGeneratedAssembly(loadContext, assembly);
        }

        public Type GetType(string fullName)
        {
            var type = _assembly.GetType(fullName);
            Assert.NotNull(type, $"Type `{fullName}` not found in compiled assembly.");
            return type!;
        }

        public void Dispose()
        {
            _loadContext.Unload();
        }

        private static IReadOnlyList<MetadataReference> GetMetadataReferences()
        {
            var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
            Assert.NotNull(tpa, "TRUSTED_PLATFORM_ASSEMBLIES was not available.");
            return tpa!
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(path => MetadataReference.CreateFromFile(path))
                .ToList();
        }
    }
}
