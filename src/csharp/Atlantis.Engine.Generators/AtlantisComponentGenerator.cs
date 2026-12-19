using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Atlantis.Engine.Generators;

// Zero-NuGet Roslyn incremental generator validating [AtlantisComponent] structs and emitting C11 layouts & schema (Spec 0208 R2).
[Generator(LanguageNames.CSharp)]
public sealed class AtlantisComponentGenerator : IIncrementalGenerator
{
    private const string ComponentAttributeMetadataName = "Atlantis.Engine.AtlantisComponentAttribute";
    private const string StructLayoutAttributeMetadataName = "System.Runtime.InteropServices.StructLayoutAttribute";

    private static readonly DiagnosticDescriptor DiagMustBePartialStruct = new(
        id: "ATL001",
        title: "[AtlantisComponent] must be a partial struct",
        messageFormat: "[AtlantisComponent] type '{0}' must be declared as a partial struct (and any enclosing types must be partial)",
        category: "Atlantis.Component",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DiagInvalidFieldType = new(
        id: "ATL002",
        title: "Non-blittable or unsupported [AtlantisComponent] field type",
        messageFormat: "Field '{0}' of type '{1}' in [AtlantisComponent] '{2}' is not a supported C11-blittable unmanaged value type (replace bool with byte; managed references and pointers are forbidden)",
        category: "Atlantis.Component",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DiagGenericOrEmpty = new(
        id: "ATL003",
        title: "[AtlantisComponent] cannot be generic or empty",
        messageFormat: "[AtlantisComponent] '{0}' must not be generic and must declare at least one instance field",
        category: "Atlantis.Component",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DiagAutoLayoutForbidden = new(
        id: "ATL004",
        title: "LayoutKind.Auto is forbidden on [AtlantisComponent]",
        messageFormat: "[AtlantisComponent] '{0}' must not specify [StructLayout(LayoutKind.Auto)]",
        category: "Atlantis.Component",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<ComponentModel> models = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                fullyQualifiedMetadataName: ComponentAttributeMetadataName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => AnalyzeCandidate(ctx))
            .Where(static m => m is not null)!;

        context.RegisterSourceOutput(models.Collect(), static (spc, collected) => EmitAll(spc, collected));
    }

    private static ComponentModel AnalyzeCandidate(GeneratorAttributeSyntaxContext ctx)
    {
        var diagnostics = new List<Diagnostic>();
        var typeDecl = (TypeDeclarationSyntax)ctx.TargetNode;
        var symbol = (INamedTypeSymbol)ctx.TargetSymbol;
        Location typeLoc = typeDecl.Identifier.GetLocation();
        string fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty);

        // ATL001: Must be a partial struct (and every enclosing type must be partial).
        bool isStruct = symbol.TypeKind == TypeKind.Struct && typeDecl is StructDeclarationSyntax;
        bool isPartial = typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword);
        bool enclosingPartial = true;
        for (SyntaxNode? parent = typeDecl.Parent; parent is TypeDeclarationSyntax parentType; parent = parent.Parent)
        {
            if (!parentType.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                enclosingPartial = false;
                break;
            }
        }
        if (!isStruct || !isPartial || !enclosingPartial)
        {
            diagnostics.Add(Diagnostic.Create(DiagMustBePartialStruct, typeLoc, fullName));
        }

        // ATL004: Explicit LayoutKind.Auto is forbidden.
        bool hasStructLayoutAttr = false;
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == StructLayoutAttributeMetadataName)
            {
                hasStructLayoutAttr = true;
                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int layoutVal && layoutVal == 3)
                {
                    diagnostics.Add(Diagnostic.Create(DiagAutoLayoutForbidden, typeLoc, fullName));
                }
            }
        }

        // ATL003: Reject generic types and zero-field structs.
        var instanceFields = symbol.GetMembers()
            .OfType<IFieldSymbol>()
            .Where(static f => !f.IsStatic && !f.IsConst)
            .ToList();
        if (symbol.IsGenericType || instanceFields.Count == 0)
        {
            diagnostics.Add(Diagnostic.Create(DiagGenericOrEmpty, typeLoc, fullName));
        }

        // ATL002: Validate every field type and compute C11 natural-alignment layout.
        var fieldInfos = new List<FieldInfo>(instanceFields.Count);
        int offset = 0;
        int maxAlign = 1;
        var visited = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default) { symbol };

        foreach (IFieldSymbol field in instanceFields)
        {
            Location fieldLoc = field.Locations.FirstOrDefault() ?? typeLoc;
            if (!TryResolveFieldLayout(field.Type, visited, out string kindName, out int size, out int align))
            {
                diagnostics.Add(Diagnostic.Create(
                    DiagInvalidFieldType,
                    fieldLoc,
                    field.Name,
                    field.Type.ToDisplayString(),
                    fullName));
                continue;
            }

            offset = AlignUp(offset, align);
            fieldInfos.Add(new FieldInfo(
                Name: field.Name,
                DisplayType: field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                KindName: kindName,
                OffsetBytes: offset,
                SizeBytes: size,
                AlignmentBytes: align,
                IsImplicit: field.IsImplicitlyDeclared,
                IsReadOnly: field.IsReadOnly,
                IsEnum: field.Type.TypeKind == TypeKind.Enum));
            offset += size;
            if (align > maxAlign) maxAlign = align;
        }

        int totalSize = instanceFields.Count > 0 ? AlignUp(offset, maxAlign) : 0;

        // Capture namespace and enclosing type chain for valid nested partial emission.
        string ns = symbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : symbol.ContainingNamespace.ToDisplayString();
        var parents = new List<EnclosingTypeInfo>();
        for (INamedTypeSymbol? p = symbol.ContainingType; p is not null; p = p.ContainingType)
        {
            string kw = p.TypeKind == TypeKind.Struct
                ? (p.IsReadOnly ? "readonly partial struct" : "partial struct")
                : "partial class";
            parents.Add(new EnclosingTypeInfo(kw, p.Name));
        }
        parents.Reverse();

        return new ComponentModel(
            FullName: fullName,
            Namespace: ns,
            Name: symbol.Name,
            IsReadOnly: symbol.IsReadOnly,
            HasStructLayoutAttribute: hasStructLayoutAttr,
            TypeId: ComputeFnv1a64(fullName),
            SizeBytes: totalSize,
            AlignmentBytes: maxAlign,
            EnclosingTypes: parents,
            Fields: fieldInfos,
            Diagnostics: diagnostics);
    }

    private static bool TryResolveFieldLayout(
        ITypeSymbol type, HashSet<INamedTypeSymbol> visiting, out string kindName, out int size, out int align)
    {
        kindName = string.Empty;
        size = 0;
        align = 0;

        if (type.TypeKind == TypeKind.Pointer || type.TypeKind == TypeKind.FunctionPointer || !type.IsValueType)
            return false;

        switch (type.SpecialType)
        {
            case SpecialType.System_SByte: kindName = "Int8"; size = 1; align = 1; return true;
            case SpecialType.System_Byte: kindName = "UInt8"; size = 1; align = 1; return true;
            case SpecialType.System_Int16: kindName = "Int16"; size = 2; align = 2; return true;
            case SpecialType.System_UInt16: kindName = "UInt16"; size = 2; align = 2; return true;
            case SpecialType.System_Int32: kindName = "Int32"; size = 4; align = 4; return true;
            case SpecialType.System_UInt32: kindName = "UInt32"; size = 4; align = 4; return true;
            case SpecialType.System_Int64: kindName = "Int64"; size = 8; align = 8; return true;
            case SpecialType.System_UInt64: kindName = "UInt64"; size = 8; align = 8; return true;
            case SpecialType.System_Single: kindName = "Float32"; size = 4; align = 4; return true;
            case SpecialType.System_Double: kindName = "Float64"; size = 8; align = 8; return true;
            case SpecialType.System_Boolean:
            case SpecialType.System_Char:
            case SpecialType.System_IntPtr:
            case SpecialType.System_UIntPtr:
            case SpecialType.System_Decimal:
                return false;
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.TypeKind == TypeKind.Enum && named.EnumUnderlyingType is not null)
                return TryResolveFieldLayout(named.EnumUnderlyingType, visiting, out kindName, out size, out align);

            string full = named.ToDisplayString();
            switch (full)
            {
                case "System.Numerics.Vector2": kindName = "Vector2"; size = 8; align = 4; return true;
                case "System.Numerics.Vector3": kindName = "Vector3"; size = 12; align = 4; return true;
                case "System.Numerics.Vector4": kindName = "Vector4"; size = 16; align = 4; return true;
                case "System.Numerics.Quaternion": kindName = "Quaternion"; size = 16; align = 4; return true;
                case "Atlantis.Gameplay.EntityGuid": kindName = "EntityGuid"; size = 16; align = 4; return true;
                case "Atlantis.Gameplay.AssetGuid": kindName = "AssetGuid"; size = 16; align = 4; return true;
            }

            if (named.TypeKind == TypeKind.Struct && !named.IsGenericType && HasComponentAttribute(named))
            {
                if (!visiting.Add(named)) return false;
                try
                {
                    var nestedFields = named.GetMembers()
                        .OfType<IFieldSymbol>()
                        .Where(static f => !f.IsStatic && !f.IsConst)
                        .ToList();
                    if (nestedFields.Count == 0) return false;
                    int nestedOffset = 0;
                    int nestedMaxAlign = 1;
                    foreach (IFieldSymbol nf in nestedFields)
                    {
                        if (!TryResolveFieldLayout(nf.Type, visiting, out _, out int nfSize, out int nfAlign))
                            return false;
                        nestedOffset = AlignUp(nestedOffset, nfAlign);
                        nestedOffset += nfSize;
                        if (nfAlign > nestedMaxAlign) nestedMaxAlign = nfAlign;
                    }
                    kindName = "Struct";
                    size = AlignUp(nestedOffset, nestedMaxAlign);
                    align = nestedMaxAlign;
                    return true;
                }
                finally
                {
                    visiting.Remove(named);
                }
            }
        }

        return false;
    }

    private static bool HasComponentAttribute(INamedTypeSymbol symbol)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == ComponentAttributeMetadataName) return true;
        }
        return false;
    }

    private static void EmitAll(SourceProductionContext spc, ImmutableArray<ComponentModel> models)
    {
        if (models.IsDefaultOrEmpty) return;

        var valid = new List<ComponentModel>(models.Length);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (ComponentModel m in models.OrderBy(static x => x.FullName, StringComparer.Ordinal))
        {
            foreach (Diagnostic d in m.Diagnostics) spc.ReportDiagnostic(d);
            if (m.Diagnostics.Count == 0 && seenNames.Add(m.FullName))
            {
                valid.Add(m);
                EmitComponentSource(spc, m);
            }
        }

        if (valid.Count > 0) EmitAssemblyRegistry(spc, valid);
    }

    private static void EmitComponentSource(SourceProductionContext spc, ComponentModel m)
    {
        var sb = new StringBuilder();
        sb.Append("// <auto-generated/>\n");
        sb.Append("#nullable enable\n");
        sb.Append("using System.Runtime.CompilerServices;\n");
        sb.Append("using System.Runtime.InteropServices;\n\n");

        string indent = string.Empty;
        if (!string.IsNullOrEmpty(m.Namespace))
        {
            sb.Append("namespace ").Append(m.Namespace).Append("\n{\n");
            indent += "    ";
        }
        foreach (EnclosingTypeInfo parent in m.EnclosingTypes)
        {
            sb.Append(indent).Append(parent.Keywords).Append(' ').Append(parent.Name).Append("\n");
            sb.Append(indent).Append("{\n");
            indent += "    ";
        }

        if (!m.HasStructLayoutAttribute)
            sb.Append(indent).Append("[StructLayout(LayoutKind.Sequential)]\n");

        string structKw = m.IsReadOnly ? "readonly partial struct" : "partial struct";
        sb.Append(indent).Append(structKw).Append(' ').Append(m.Name).Append("\n");
        sb.Append(indent).Append("{\n");
        string body = indent + "    ";

        sb.Append(body).Append("public static global::Atlantis.Engine.ComponentLayoutDescriptor AtlantisLayout { get; } =\n");
        sb.Append(body).Append("    new global::Atlantis.Engine.ComponentLayoutDescriptor(\n");
        sb.Append(body).Append("        \"").Append(Escape(m.FullName)).Append("\",\n");
        sb.Append(body).Append("        0x").Append(m.TypeId.ToString("x16", CultureInfo.InvariantCulture)).Append("UL,\n");
        sb.Append(body).Append("        ").Append(m.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
        sb.Append(body).Append("        ").Append(m.AlignmentBytes.ToString(CultureInfo.InvariantCulture)).Append(",\n");
        sb.Append(body).Append("        new global::Atlantis.Engine.ComponentFieldDescriptor[]\n");
        sb.Append(body).Append("        {\n");
        foreach (FieldInfo f in m.Fields)
        {
            sb.Append(body).Append("            new(\"").Append(Escape(f.Name))
              .Append("\", global::Atlantis.Engine.ComponentFieldKind.").Append(f.KindName)
              .Append(", ").Append(f.OffsetBytes.ToString(CultureInfo.InvariantCulture))
              .Append(", ").Append(f.SizeBytes.ToString(CultureInfo.InvariantCulture))
              .Append(", ").Append(f.AlignmentBytes.ToString(CultureInfo.InvariantCulture)).Append("),\n");
        }
        sb.Append(body).Append("        });\n\n");

        sb.Append(body).Append("public static void VerifyAtlantisLayout()\n");
        sb.Append(body).Append("{\n");
        string vbody = body + "    ";
        sb.Append(vbody).Append("int actualSize = Unsafe.SizeOf<").Append(m.Name).Append(">();\n");
        sb.Append(vbody).Append("if (actualSize != ").Append(m.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append(")\n");
        sb.Append(vbody).Append("    throw new global::System.InvalidOperationException($\"Component size mismatch for ")
          .Append(Escape(m.FullName)).Append(": CLR={actualSize}, C11=").Append(m.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append("\");\n");

        bool hasExplicit = m.Fields.Any(static f => !f.IsImplicit);
        if (hasExplicit)
        {
            sb.Append(vbody).Append(m.Name).Append(" sample = default;\n");
            sb.Append(vbody).Append("ref byte baseRef = ref Unsafe.As<").Append(m.Name).Append(", byte>(ref sample);\n");
        }
        foreach (FieldInfo f in m.Fields)
        {
            if (f.IsImplicit)
            {
                sb.Append(vbody).Append("global::Atlantis.Engine.ComponentLayout.VerifyFieldOffset(\"")
                  .Append(Escape(m.FullName)).Append("\", \"").Append(Escape(f.Name))
                  .Append("\", (int)Marshal.OffsetOf<").Append(m.Name).Append(">(\"")
                  .Append(Escape(f.Name)).Append("\"), ").Append(f.OffsetBytes.ToString(CultureInfo.InvariantCulture)).Append(");\n");
            }
            else
            {
                sb.Append(vbody).Append("global::Atlantis.Engine.ComponentLayout.VerifyFieldOffset(\"")
                  .Append(Escape(m.FullName)).Append("\", \"").Append(Escape(f.Name))
                  .Append("\", (int)Unsafe.ByteOffset(ref baseRef, ref Unsafe.As<").Append(f.DisplayType)
                  .Append(", byte>(ref Unsafe.AsRef(in sample.").Append(f.Name).Append("))), ")
                  .Append(f.OffsetBytes.ToString(CultureInfo.InvariantCulture)).Append(");\n");
            }
        }
        sb.Append(body).Append("}\n");

        if (CanEmitBinder(m))
        {
            sb.Append('\n');
            sb.Append(body).Append("public static void BindAtlantisComponent(global::Atlantis.Engine.ComponentStore target, global::Atlantis.Gameplay.EntityGuid entity, in global::Atlantis.Engine.ValidatedComponentFields fields)\n");
            sb.Append(body).Append("{\n");
            sb.Append(vbody).Append("var value = new ").Append(m.Name).Append("\n");
            sb.Append(vbody).Append("{\n");
            foreach (FieldInfo f in m.Fields)
            {
                string readExpr = $"fields.Read{f.KindName}(\"{Escape(f.Name)}\")";
                if (f.IsEnum) readExpr = $"({f.DisplayType}){readExpr}";
                sb.Append(vbody).Append("    ").Append(f.Name).Append(" = ").Append(readExpr).Append(",\n");
            }
            sb.Append(vbody).Append("};\n");
            sb.Append(vbody).Append("target.Set(entity, in value);\n");
            sb.Append(body).Append("}\n");
        }

        sb.Append(indent).Append("}\n");
        for (int i = m.EnclosingTypes.Count - 1; i >= 0; --i)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.Append(indent).Append("}\n");
        }
        if (!string.IsNullOrEmpty(m.Namespace)) sb.Append("}\n");

        string hint = m.FullName.Replace('.', '_').Replace('+', '_') + ".AtlantisComponent.g.cs";
        spc.AddSource(hint, sb.ToString());
    }

    private static void EmitAssemblyRegistry(SourceProductionContext spc, List<ComponentModel> valid)
    {
        string compactSchemaJson = BuildCompactSchemaJson(valid);
        var sb = new StringBuilder();
        sb.Append("// <auto-generated/>\n");
        sb.Append("#nullable enable\n");
        sb.Append("using System.Collections.Generic;\n\n");
        sb.Append("[assembly: global::System.Reflection.AssemblyMetadata(\"Atlantis.GameplaySchema\", \"")
          .Append(Escape(compactSchemaJson)).Append("\")]\n\n");
        sb.Append("namespace Atlantis.Generated\n{\n");
        sb.Append("    public static class AtlantisGeneratedComponents\n    {\n");
        sb.Append("        public static IReadOnlyList<global::Atlantis.Engine.ComponentLayoutDescriptor> All { get; } =\n");
        sb.Append("            new global::Atlantis.Engine.ComponentLayoutDescriptor[]\n            {\n");
        foreach (ComponentModel m in valid)
        {
            sb.Append("                global::").Append(m.FullName).Append(".AtlantisLayout,\n");
        }
        sb.Append("            };\n\n");
        sb.Append("        public static void VerifyAllLayouts()\n        {\n");
        sb.Append("            global::Atlantis.Engine.BuiltInComponents.VerifyAllLayouts();\n");
        foreach (ComponentModel m in valid)
        {
            sb.Append("            global::").Append(m.FullName).Append(".VerifyAtlantisLayout();\n");
        }
        sb.Append("        }\n\n");
        sb.Append("        public static string ExportSchemaJson() =>\n");
        sb.Append("            global::Atlantis.Engine.ComponentLayout.ExportGameplaySchemaJson(All);\n\n");
        sb.Append("        public static global::Atlantis.Engine.SceneComponentBinderRegistry CreateBinderRegistry()\n");
        sb.Append("        {\n");
        sb.Append("            var registry = new global::Atlantis.Engine.SceneComponentBinderRegistry();\n");
        sb.Append("            global::Atlantis.Engine.BuiltInComponents.RegisterAll(registry);\n");
        foreach (ComponentModel m in valid)
        {
            if (CanEmitBinder(m))
            {
                sb.Append("            registry.Register(global::").Append(m.FullName)
                  .Append(".AtlantisLayout, global::").Append(m.FullName).Append(".BindAtlantisComponent);\n");
            }
        }
        sb.Append("            return registry;\n");
        sb.Append("        }\n");
        sb.Append("    }\n}\n");

        spc.AddSource("AtlantisGeneratedComponents.g.cs", sb.ToString());
    }

    private static string BuildCompactSchemaJson(List<ComponentModel> valid)
    {
        var sb = new StringBuilder();
        sb.Append("{\"schema\":\"atlantis.gameplay_schema/1\",\"components\":[");
        for (int i = 0; i < valid.Count; ++i)
        {
            if (i > 0) sb.Append(',');
            ComponentModel m = valid[i];
            sb.Append("{\"name\":\"").Append(Escape(m.FullName))
              .Append("\",\"typeId\":\"0x").Append(m.TypeId.ToString("x16", CultureInfo.InvariantCulture))
              .Append("\",\"sizeBytes\":").Append(m.SizeBytes.ToString(CultureInfo.InvariantCulture))
              .Append(",\"alignmentBytes\":").Append(m.AlignmentBytes.ToString(CultureInfo.InvariantCulture))
              .Append(",\"fields\":[");
            for (int j = 0; j < m.Fields.Count; ++j)
            {
                if (j > 0) sb.Append(',');
                FieldInfo f = m.Fields[j];
                sb.Append("{\"name\":\"").Append(Escape(f.Name))
                  .Append("\",\"kind\":\"").Append(f.KindName)
                  .Append("\",\"offsetBytes\":").Append(f.OffsetBytes.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"sizeBytes\":").Append(f.SizeBytes.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"alignmentBytes\":").Append(f.AlignmentBytes.ToString(CultureInfo.InvariantCulture))
                  .Append('}');
            }
            sb.Append("]}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static ulong ComputeFnv1a64(string text)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        for (int i = 0; i < text.Length; ++i)
        {
            hash ^= (byte)text[i];
            hash *= prime;
        }
        return hash;
    }

    private static int AlignUp(int value, int alignment) => (value + (alignment - 1)) & ~(alignment - 1);

    private static bool CanEmitBinder(ComponentModel m) =>
        !m.IsReadOnly && m.Fields.All(static f => !f.IsImplicit && !f.IsReadOnly && f.KindName != "Struct");

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private sealed record EnclosingTypeInfo(string Keywords, string Name);
    private sealed record FieldInfo(string Name, string DisplayType, string KindName, int OffsetBytes, int SizeBytes, int AlignmentBytes, bool IsImplicit, bool IsReadOnly, bool IsEnum);
    private sealed record ComponentModel(
        string FullName,
        string Namespace,
        string Name,
        bool IsReadOnly,
        bool HasStructLayoutAttribute,
        ulong TypeId,
        int SizeBytes,
        int AlignmentBytes,
        List<EnclosingTypeInfo> EnclosingTypes,
        List<FieldInfo> Fields,
        List<Diagnostic> Diagnostics);
}
