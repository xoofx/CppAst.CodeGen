// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Runtime.InteropServices;

namespace CppAst.CodeGen.CSharp
{
    [StructLayout(LayoutKind.Explicit)]
    public class DefaultFieldConverter : ICSharpConverterPlugin
    {
        private const string BitFieldName = "__bitfield__";

        /// <inheritdoc />
        public void Register(CSharpConverter converter, CSharpConverterPipeline pipeline)
        {
            pipeline.FieldConverters.Add(ConvertField);
        }

        public static CSharpElement? ConvertField(CSharpConverter converter, CppField cppField, CSharpElement context)
        {
            // Early exit if this is a global variable (we don't handle dllexport)
            bool isConst = cppField.Type is CppQualifiedType qualifiedType && qualifiedType.Qualifier == CppTypeQualifier.Const 
                || cppField.Type is CppPointerType pointerType && pointerType.ElementType is CppQualifiedType qualifiedElementType && qualifiedElementType.Qualifier == CppTypeQualifier.Const;

            bool isExtern = cppField.StorageQualifier == CppStorageQualifier.Extern;
            var isGlobalVariable = (!(cppField.Parent is CppClass) && !isConst && !isExtern) || cppField.StorageQualifier == CppStorageQualifier.Static;
            if (isGlobalVariable)
            {
                return null;
            }

            var isParentClass = cppField.Parent is CppClass;

            var csContainer = converter.GetCSharpContainer(cppField, context);

            if (isExtern)
            {
                isConst = false;
            }
            
            var isUnion = ((cppField.Parent as CppClass)?.ClassKind ?? CppClassKind.Struct) == CppClassKind.Union;

            var csFieldName = converter.GetCSharpName(cppField, (CSharpElement)csContainer);
            
            if (cppField.IsBitField)
            {
                CSharpBitField? csBitFieldStorage = null;
                for (var index = csContainer.Members.Count - 1; index >= 0; index--)
                {
                    var member = csContainer.Members[index];
                    if (member is CSharpField csPreviousField)
                    {
                        csBitFieldStorage = csPreviousField as CSharpBitField;
                        break;
                    }
                }

                // Zero-width bitfields force alignment to the next storage unit without creating a member.
                if (cppField.BitFieldWidth == 0)
                {
                    if (csBitFieldStorage != null)
                    {
                        csBitFieldStorage.CurrentBitWidth = csBitFieldStorage.MaxBitWidth;
                    }
                    return null;
                }

                var fieldCanonicalType = cppField.Type.GetCanonicalType();
                // An enum's canonical type is its declared integer base, which can itself be a typedef.
                while (fieldCanonicalType is CppTypedef or CppEnum)
                {
                    fieldCanonicalType = fieldCanonicalType.GetCanonicalType();
                }

                if (csBitFieldStorage == null || (csBitFieldStorage.CurrentBitWidth + cppField.BitFieldWidth) > csBitFieldStorage.MaxBitWidth)
                {
                    var canonicalType = (CppPrimitiveType)fieldCanonicalType;
                    csBitFieldStorage = new CSharpBitField(BitFieldName + csContainer.Members.Count)
                    {
                        Visibility = CSharpVisibility.Private,
                    };
                    switch (canonicalType.Kind)
                    {
                        case CppPrimitiveKind.Bool:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.Byte();
                            csBitFieldStorage.MaxBitWidth = 8;
                            break;
                        case CppPrimitiveKind.WChar:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.UShort();
                            csBitFieldStorage.MaxBitWidth = 16;
                            break;
                        case CppPrimitiveKind.Char:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.Byte();
                            csBitFieldStorage.MaxBitWidth = 8;
                            break;
                        case CppPrimitiveKind.Short:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.Short();
                            csBitFieldStorage.MaxBitWidth = 16;
                            break;
                        case CppPrimitiveKind.Int:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.Int();
                            csBitFieldStorage.MaxBitWidth = 32;
                            break;
                        case CppPrimitiveKind.Long:
                            csBitFieldStorage.FieldType = CSharpHelper.GetCSharpPrimitive(converter, canonicalType);
                            csBitFieldStorage.MaxBitWidth = 64; // TODO: can be 32 or 64 depending on the platform
                            break;
                        case CppPrimitiveKind.UnsignedLong:
                            csBitFieldStorage.FieldType = CSharpHelper.GetCSharpPrimitive(converter, canonicalType);
                            csBitFieldStorage.MaxBitWidth = 64; // TODO: can be 32 or 64 depending on the platform
                            break;
                        case CppPrimitiveKind.LongLong:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.Long();
                            csBitFieldStorage.MaxBitWidth = 64;
                            break;
                        case CppPrimitiveKind.UnsignedChar:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.Byte();
                            csBitFieldStorage.MaxBitWidth = 8;
                            break;
                        case CppPrimitiveKind.UnsignedShort:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.UShort();
                            csBitFieldStorage.MaxBitWidth = 16;
                            break;
                        case CppPrimitiveKind.UnsignedInt:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.UInt();
                            csBitFieldStorage.MaxBitWidth = 32;
                            break;
                        case CppPrimitiveKind.UnsignedLongLong:
                            csBitFieldStorage.FieldType = CSharpPrimitiveType.ULong();
                            csBitFieldStorage.MaxBitWidth = 64;
                            break;
                        default:
                            csBitFieldStorage.FieldType = new CSharpFreeType("unsupported_bitfield_type_" + canonicalType);
                            csBitFieldStorage.MaxBitWidth = 128;
                            break;
                    }
                    csContainer.Members.Add(csBitFieldStorage);
                }

                int currentBitOffset = csBitFieldStorage.CurrentBitWidth;
                int bitWidth = cppField.BitFieldWidth;
                csBitFieldStorage.CurrentBitWidth += bitWidth;

                var csProperty = new CSharpProperty(csFieldName)
                {
                    CppElement = cppField,
                    LinkedField = csBitFieldStorage,
                };
                converter.ApplyDefaultVisibility(csProperty, csContainer);
                csProperty.Comment = converter.GetCSharpComment(cppField, csProperty);

                ulong bitmask = bitWidth >= 64 ? ulong.MaxValue : ((1UL << bitWidth) - 1UL);
                var bitmaskStr = $"0b{Convert.ToString(unchecked((long)bitmask), 2)}";
                ulong storageMask = csBitFieldStorage.MaxBitWidth >= 64 ? ulong.MaxValue : ((1UL << csBitFieldStorage.MaxBitWidth) - 1UL);
                ulong notBitMask = (~(bitmask << currentBitOffset)) & storageMask;
                var notBitMaskStr = Convert.ToString(unchecked((long)notBitMask), 2);
                if (csBitFieldStorage.MaxBitWidth <= 64 && notBitMaskStr.Length < csBitFieldStorage.MaxBitWidth)
                {
                    notBitMaskStr = notBitMaskStr.PadLeft(csBitFieldStorage.MaxBitWidth, '0');
                }

                csProperty.ReturnType = converter.GetCSharpType(cppField.Type, csProperty);

                var unwrappedReturnType = csProperty.ReturnType is CSharpTypeWithAttributes typeWithAttributes
                    ? typeWithAttributes.ElementType
                    : csProperty.ReturnType;
                var storagePrimitiveKind = (csBitFieldStorage.FieldType as CSharpPrimitiveType)?.Kind;
                bool isNarrowStorage = storagePrimitiveKind is CSharpPrimitiveKind.Byte
                    or CSharpPrimitiveKind.SByte
                    or CSharpPrimitiveKind.Short
                    or CSharpPrimitiveKind.UShort;
                bool isBoolReturn = unwrappedReturnType is CSharpPrimitiveType { Kind: CSharpPrimitiveKind.Bool };
                bool isValueSigned = IsSignedBitFieldType(unwrappedReturnType, fieldCanonicalType, converter.Options);
                bool isSignedReturn = !isBoolReturn && unwrappedReturnType is not CSharpEnum && isValueSigned;
                bool isStorageSigned = storagePrimitiveKind is CSharpPrimitiveKind.SByte
                    or CSharpPrimitiveKind.Short
                    or CSharpPrimitiveKind.Int
                    or CSharpPrimitiveKind.Long
                    or CSharpPrimitiveKind.IntPtr;
                bool needsSignedMaskCastInGetter = (storagePrimitiveKind == CSharpPrimitiveKind.Int && bitWidth >= 32)
                    || (storagePrimitiveKind == CSharpPrimitiveKind.Long && bitWidth >= 64);
                bool needsUncheckedValueCast = !isBoolReturn && !isNarrowStorage && (isStorageSigned != isValueSigned);
                CSharpType? intermediateValueType = null;
                if (!isBoolReturn && unwrappedReturnType is CSharpStruct && fieldCanonicalType is CppPrimitiveType cppCanonicalPrimitive)
                {
                    var canonicalCSharpType = DefaultTypeConverter.GetCSharpPrimitiveType(converter, cppCanonicalPrimitive, csProperty);
                    if (canonicalCSharpType is CSharpPrimitiveType canonicalPrimitive && canonicalPrimitive.Kind != storagePrimitiveKind)
                    {
                        intermediateValueType = canonicalPrimitive;
                    }
                }

                csProperty.GetBody = (writer, element) =>
                {
                    if (isBoolReturn)
                    {
                        writer.Write($"return (({csBitFieldStorage.Name} >> {currentBitOffset}) & {bitmaskStr}) != 0;");
                        writer.WriteLine();
                        return;
                    }

                    writer.Write("return unchecked((");
                    csProperty.ReturnType.DumpReferenceTo(writer);
                    writer.Write(")");
                    if (intermediateValueType != null)
                    {
                        writer.Write("(");
                        intermediateValueType.DumpReferenceTo(writer);
                        writer.Write(")");
                    }
                    if (isSignedReturn)
                    {
                        int shiftBitWidth = csBitFieldStorage.MaxBitWidth > 32 ? 64 : 32;
                        int leftShift = shiftBitWidth - (currentBitOffset + bitWidth);
                        int rightShift = shiftBitWidth - bitWidth;
                        bool needsSignedStorageCast = storagePrimitiveKind is CSharpPrimitiveKind.UInt or CSharpPrimitiveKind.ULong;
                        string storageExpr = needsSignedStorageCast
                            ? $"(({(shiftBitWidth > 32 ? "long" : "int")}){csBitFieldStorage.Name})"
                            : csBitFieldStorage.Name;

                        if (leftShift == 0 && rightShift == 0)
                        {
                            writer.Write(storageExpr);
                        }
                        else if (leftShift == 0)
                        {
                            writer.Write($"({storageExpr} >> {rightShift})");
                        }
                        else
                        {
                            writer.Write($"(({storageExpr} << {leftShift}) >> {rightShift})");
                        }
                    }
                    else
                    {
                        writer.Write($"(({csBitFieldStorage.Name} >> {currentBitOffset}) & ");
                        if (needsSignedMaskCastInGetter)
                        {
                            writer.Write("unchecked((");
                            csBitFieldStorage.FieldType?.DumpReferenceTo(writer);
                            writer.Write($"){bitmaskStr})");
                        }
                        else
                        {
                            writer.Write(bitmaskStr);
                        }
                        writer.Write(")");
                    }
                    writer.Write(");");
                    writer.WriteLine();
                };
                csProperty.SetBody = (writer, element) =>
                {
                    writer.Write($"{csBitFieldStorage.Name} = ");
                    if (isNarrowStorage)
                    {
                        writer.Write("unchecked((");
                        csBitFieldStorage.FieldType?.DumpReferenceTo(writer);
                        writer.Write(")(");
                    }
                    writer.Write($"({csBitFieldStorage.Name} & unchecked((");
                    csBitFieldStorage.FieldType?.DumpReferenceTo(writer);
                    writer.Write($")0b{notBitMaskStr})) | ((");
                    if (isBoolReturn)
                    {
                        writer.Write("(value ? (");
                        csBitFieldStorage.FieldType?.DumpReferenceTo(writer);
                        writer.Write(")1 : (");
                        csBitFieldStorage.FieldType?.DumpReferenceTo(writer);
                        writer.Write(")0)");
                    }
                    else
                    {
                        writer.Write(needsUncheckedValueCast ? "unchecked((" : "((");
                        csBitFieldStorage.FieldType?.DumpReferenceTo(writer);
                        writer.Write(")");
                        if (intermediateValueType != null)
                        {
                            writer.Write("(");
                            intermediateValueType.DumpReferenceTo(writer);
                            writer.Write(")");
                        }
                        writer.Write("value)");
                    }
                    writer.Write(" & unchecked((");
                    csBitFieldStorage.FieldType?.DumpReferenceTo(writer);
                    writer.Write($"){bitmaskStr})) << {currentBitOffset})");
                    if (isNarrowStorage)
                    {
                        writer.Write("))");
                    }
                    writer.Write(";");
                    writer.WriteLine();
                };

                csContainer.Members.Add(csProperty);
                return csProperty;
            }


            if (isExtern)
            {
                var csProperty = new CSharpProperty(csFieldName) { CppElement = cppField };
                converter.ApplyDefaultVisibility(csProperty, csContainer);

                csContainer.Members.Add(csProperty);

                csProperty.Comment = converter.GetCSharpComment(cppField, csProperty);

                csProperty.ReturnType = converter.GetCSharpType(cppField.Type, csProperty);

                csProperty.GetBodyInlined = "throw new NotImplementedException()";

                csProperty.Modifiers = CSharpModifiers.Static;

                return csProperty;
            }
            else
            {
                var csField = new CSharpField(csFieldName) { CppElement = cppField };
                converter.ApplyDefaultVisibility(csField, csContainer);

                csContainer.Members.Add(csField);

                csField.Comment = converter.GetCSharpComment(cppField, csField);

                if (isUnion)
                {
                    csField.Attributes.Add(new CSharpFreeAttribute("FieldOffset(0)"));
                    converter.AddUsing(csContainer, "System.Runtime.InteropServices");
                }

                if (isConst)
                {
                    if (isParentClass)
                    {
                        //csField.Modifiers |= CSharpModifiers.ReadOnly;
                    }
                    else
                    {
                        csField.Modifiers |= CSharpModifiers.Const;
                    }
                }

                csField.FieldType = converter.GetCSharpType(cppField.Type, csField);

                if (cppField.InitValue?.Value is not null)
                {
                    csField.InitValue = cppField.InitValue.Value.ToString();
                    // Quote strings
                    if (csField.FieldType is CSharpPrimitiveType primitive && primitive.Kind == CSharpPrimitiveKind.String)
                    {
                        csField.InitValue = $"\"{csField.InitValue}\"";
                    }
                }

                return csField;
            }
        }
        private static bool IsSignedBitFieldType(CSharpType returnType, CppType canonicalType, CSharpConverterOptions options)
        {
            if (returnType is CSharpPrimitiveType primitiveType)
            {
                return primitiveType.Kind is CSharpPrimitiveKind.SByte
                    or CSharpPrimitiveKind.Short
                    or CSharpPrimitiveKind.Int
                    or CSharpPrimitiveKind.Long
                    or CSharpPrimitiveKind.IntPtr;
            }

            if (canonicalType is CppPrimitiveType cppPrimitiveType)
            {
                return cppPrimitiveType.Kind is CppPrimitiveKind.Short
                    or CppPrimitiveKind.Int
                    or CppPrimitiveKind.Long
                    or CppPrimitiveKind.LongLong
                    or CppPrimitiveKind.IntPtr
                    || (cppPrimitiveType.Kind == CppPrimitiveKind.Char && !options.CharAsByte);
            }

            return false;
        }

        private static bool IsPrimitiveType(CppType cppType)
        {
            var canonicalType = cppType.GetCanonicalType();
            return canonicalType is CppPointerType || canonicalType is CppPrimitiveType || (canonicalType is CppQualifiedType qualifiedType && qualifiedType.ElementType is CppPrimitiveType);
        }
    }

}
