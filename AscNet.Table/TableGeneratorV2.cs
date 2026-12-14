using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace AscNet.Table
{
    [Generator]
    public class TableGeneratorV2 : IIncrementalGenerator
    {
        private static readonly string[] LineSeparators = new[] { "\r\n", "\n" };

        private static readonly DiagnosticDescriptor GenerationErrorDiagnostic = new(
            id: "ASCTAB001",
            title: "Table source generation failed",
            messageFormat: "Failed to generate table class for '{0}': {1}",
            category: "AscNet.Table",
            defaultSeverity: DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        private static readonly DiagnosticDescriptor EmptyTableDiagnostic = new(
            id: "ASCTAB002",
            title: "Empty table TSV skipped",
            messageFormat: "Table TSV '{0}' is empty and was skipped",
            category: "AscNet.Table",
            defaultSeverity: DiagnosticSeverity.Info,
            isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            IncrementalValuesProvider<TableGenerationResult> tables = context.AdditionalTextsProvider
                .Where(static text => text.Path.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase))
                .Select(static (text, cancellationToken) => GenerateTable(text, cancellationToken));

            context.RegisterSourceOutput(tables, static (spc, result) =>
            {
                switch (result.Kind)
                {
                    case ResultKind.Generated:
                        spc.AddSource(result.HintName!, result.SourceText!);
                        break;
                    case ResultKind.Empty:
                        spc.ReportDiagnostic(Diagnostic.Create(EmptyTableDiagnostic, Location.None, result.Path));
                        break;
                    case ResultKind.Error:
                        spc.ReportDiagnostic(Diagnostic.Create(GenerationErrorDiagnostic, Location.None, result.Path, result.ErrorMessage));
                        break;
                }
            });
        }

        private static TableGenerationResult GenerateTable(AdditionalText table, CancellationToken cancellationToken)
        {
            try
            {
                if (!TryExtractNamespaceSuffix(table.Path, out string ns))
                    return TableGenerationResult.Error(table.Path, "Could not locate '/Resources/table/' or '/table/' directory segment in path.");

                SourceText? sourceText = table.GetText(cancellationToken);
                if (sourceText is null)
                    return TableGenerationResult.Error(table.Path, "Could not read file text.");

                string content = sourceText.ToString();
                string[] lines = content.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                    return TableGenerationResult.Empty(table.Path);

                string[] headers = lines[0].Split('\t');
                Dictionary<string, MemberType> membersByName = new(headers.Length, StringComparer.Ordinal);
                List<MemberType> uniqueMembers = new(headers.Length);
                MemberType[] columnMembers = new MemberType[headers.Length];

                for (int i = 0; i < headers.Length; i++)
                {
                    string head = headers[i];
                    int bracketIdx = head.IndexOf('[');
                    string name = bracketIdx >= 0 ? head.Substring(0, bracketIdx) : head;

                    if (!membersByName.TryGetValue(name, out MemberType? member))
                    {
                        member = new MemberType(name);
                        membersByName.Add(name, member);
                        uniqueMembers.Add(member);
                    }

                    // Indexed columns share inference so later cells can promote the element type.
                    member.ColumnCount++;
                    columnMembers[i] = member;
                }

                for (int rowIndex = 1; rowIndex < lines.Length; rowIndex++)
                {
                    if ((rowIndex & 0xFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    string[] values = lines[rowIndex].Split('\t');
                    if (values.Length > columnMembers.Length)
                    {
                        return TableGenerationResult.Error(
                            table.Path,
                            $"Row {rowIndex + 1} has {values.Length} columns, exceeding header column count {columnMembers.Length}.");
                    }

                    for (int colIndex = 0; colIndex < values.Length; colIndex++)
                    {
                        string value = values[colIndex];
                        MemberType memberType = columnMembers[colIndex];
                        if (string.IsNullOrEmpty(value))
                        {
                            memberType.Nullable = true;
                        }
                        else if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        {
                            if (memberType.Type == InferredType.None)
                                memberType.Type = InferredType.Int;
                        }
                        else if ((value.IndexOf('.') >= 0 || value.IndexOf('e') >= 0 || value.IndexOf('E') >= 0)
                            // Q32.32 authority uses unprefixed 16-digit hex words, including E-only words.
                            && !(value.Length == 16 && ulong.TryParse(value, NumberStyles.AllowHexSpecifier,
                                CultureInfo.InvariantCulture, out _))
                            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                            && !double.IsNaN(number) && !double.IsInfinity(number))
                        {
                            if (memberType.Type != InferredType.String)
                                memberType.Type = InferredType.Double;
                        }
                        else
                        {
                            memberType.Type = InferredType.String;
                        }
                    }
                }

                string tableName = Path.GetFileNameWithoutExtension(table.Path);
                string className = tableName + "Table";
                string relativeFile = ExtractRelativeResourcePath(table.Path);

                List<MemberType> emittedMembers = new(uniqueMembers.Count);
                StringBuilder sb = new(2048);
                sb.Append("// <auto-generated/>\r\nnamespace AscNet.Table.V2").Append(ns).Append("\r\n{\r\n");
                sb.Append("    #nullable enable\r\n");
                sb.Append("    #pragma warning disable CS8618, CS8602 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.\r\n");
                sb.Append("    public class ").Append(className).Append(" : global::AscNet.Common.Util.ITableRowParserUtf8<").Append(className).Append(">\r\n");
                sb.Append("    {\r\n");
                sb.Append("        public static string File => \"").Append(relativeFile).Append("\";\r\n\r\n        ");

                for (int i = 0; i < uniqueMembers.Count; i++)
                {
                    MemberType memberType = uniqueMembers[i];
                    if (memberType.Type == InferredType.None || string.IsNullOrEmpty(memberType.Name))
                        continue;

                    emittedMembers.Add(memberType);

                    string clrType = memberType.Type switch
                    {
                        InferredType.Int => "System.Int32",
                        InferredType.Double => "System.Double",
                        _ => "System.String"
                    };

                    if (memberType.ColumnCount > 1)
                    {
                        sb.Append("public List<").Append(clrType).Append("> ").Append(memberType.Name).Append(" { get; set; }\r\n\t");
                    }
                    else
                    {
                        sb.Append("public ").Append(clrType);
                        if (memberType.Nullable)
                            sb.Append('?');
                        sb.Append(' ').Append(memberType.Name).Append(" { get; set; }");
                        if (memberType.Type == InferredType.String)
                            sb.Append(" = string.Empty;");
                        sb.Append("\r\n\t");
                    }
                }

                EmitRowParser(sb, className, emittedMembers);

                sb.Append("    }\r\n}");

                string hintName = $"V2{ns}.{tableName}V2.g.cs";
                return TableGenerationResult.Generated(table.Path, hintName, sb.ToString());
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return TableGenerationResult.Error(table.Path, $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void EmitRowParser(StringBuilder sb, string className, List<MemberType> members)
        {
            sb.Append("\r\n        static int global::AscNet.Common.Util.ITableRowParser<").Append(className)
              .Append(">.ResolveMember(string __name, out bool __isList)\r\n        {\r\n");

            if (members.Count == 0)
            {
                sb.Append("            __isList = false;\r\n            return -1;\r\n        }\r\n\r\n");
                sb.Append("        static ").Append(className).Append(" global::AscNet.Common.Util.ITableRowParser<").Append(className)
                  .Append(">.ParseRow(global::System.ReadOnlySpan<char> __line, global::System.ReadOnlySpan<int> __colMap, global::AscNet.Common.Util.TableStringPool __stringPool) => new ")
                  .Append(className).Append("();\r\n\r\n");
                sb.Append("        static ").Append(className).Append(" global::AscNet.Common.Util.ITableRowParserUtf8<").Append(className)
                  .Append(">.ParseRowUtf8(global::System.ReadOnlySpan<byte> __line, global::System.ReadOnlySpan<int> __colMap, global::AscNet.Common.Util.TableStringPool __stringPool, global::AscNet.Common.Util.TableListPool __listPool) => new ")
                  .Append(className).Append("();\r\n");
                return;
            }

            sb.Append("            switch (__name)\r\n            {\r\n");
            for (int i = 0; i < members.Count; i++)
            {
                MemberType m = members[i];
                sb.Append("                case \"").Append(m.Name).Append("\": __isList = ")
                  .Append(m.ColumnCount > 1 ? "true" : "false").Append("; return ").Append(i).Append(";\r\n");
            }
            sb.Append("                default: __isList = false; return -1;\r\n            }\r\n        }\r\n\r\n");

            sb.Append("        static ").Append(className).Append(" global::AscNet.Common.Util.ITableRowParser<").Append(className)
              .Append(">.ParseRow(global::System.ReadOnlySpan<char> __line, global::System.ReadOnlySpan<int> __colMap, global::AscNet.Common.Util.TableStringPool __stringPool)\r\n        {\r\n");
            sb.Append("            ").Append(className).Append(" __row = new ").Append(className).Append("();\r\n");

            for (int i = 0; i < members.Count; i++)
            {
                MemberType m = members[i];
                if (m.ColumnCount <= 1)
                    continue;

                string elemType = m.Type switch
                {
                    InferredType.Int => "int",
                    InferredType.Double => "double",
                    _ => "string"
                };
                sb.Append("            global::System.Collections.Generic.List<").Append(elemType).Append(">? __l").Append(i)
                  .Append(" = null; int __p").Append(i).Append(" = 0;\r\n");
            }

            sb.Append("            int __col = 0;\r\n");
            sb.Append("            int __pos = 0;\r\n");
            sb.Append("            while (__col < __colMap.Length)\r\n            {\r\n");
            sb.Append("                int __tab = __line.Slice(__pos).IndexOf('\\t');\r\n");
            sb.Append("                global::System.ReadOnlySpan<char> __cell = __tab >= 0 ? __line.Slice(__pos, __tab) : __line.Slice(__pos);\r\n");
            sb.Append("                int __member = __colMap[__col];\r\n");
            sb.Append("                if (__member >= 0)\r\n                {\r\n");
            sb.Append("                    switch (__member)\r\n                    {\r\n");

            for (int i = 0; i < members.Count; i++)
            {
                MemberType m = members[i];
                sb.Append("                        case ").Append(i).Append(": ");
                if (m.ColumnCount > 1)
                {
                    switch (m.Type)
                    {
                        case InferredType.Int:
                            sb.Append("global::AscNet.Common.Util.TableReaderV2.AddIntCell(ref __l").Append(i).Append(", ref __p").Append(i).Append(", __cell); break;\r\n");
                            break;
                        case InferredType.Double:
                            sb.Append("global::AscNet.Common.Util.TableReaderV2.AddDoubleCell(ref __l").Append(i).Append(", ref __p").Append(i).Append(", __cell); break;\r\n");
                            break;
                        default:
                            sb.Append("global::AscNet.Common.Util.TableReaderV2.AddStringCell(ref __l").Append(i).Append(", ref __p").Append(i).Append(", __cell, __stringPool); break;\r\n");
                            break;
                    }
                }
                else
                {
                    switch (m.Type)
                    {
                        case InferredType.Int:
                            sb.Append("if (!__cell.IsEmpty) __row.").Append(m.Name)
                              .Append(" = global::System.Int32.Parse(__cell, global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture); break;\r\n");
                            break;
                        case InferredType.Double:
                            sb.Append("if (!__cell.IsEmpty) __row.").Append(m.Name)
                              .Append(" = global::System.Double.Parse(__cell, global::System.Globalization.NumberStyles.Float, global::System.Globalization.CultureInfo.InvariantCulture); break;\r\n");
                            break;
                        default:
                            sb.Append("__row.").Append(m.Name)
                              .Append(" = __cell.IsEmpty ? string.Empty : __stringPool.Intern(__cell); break;\r\n");
                            break;
                    }
                }
            }

            sb.Append("                    }\r\n                }\r\n");
            sb.Append("                if (__tab < 0) break;\r\n");
            sb.Append("                __pos += __tab + 1;\r\n");
            sb.Append("                __col++;\r\n            }\r\n");

            for (int i = 0; i < members.Count; i++)
            {
                MemberType m = members[i];
                if (m.ColumnCount <= 1)
                    continue;

                string elemType = m.Type switch
                {
                    InferredType.Int => "int",
                    InferredType.Double => "double",
                    _ => "string"
                };
                sb.Append("            if (__l").Append(i).Append(" is not null) __row.").Append(m.Name).Append(" = __l").Append(i)
                  .Append("; else __row.").Append(m.Name)
                  .Append(" = new global::System.Collections.Generic.List<").Append(elemType).Append(">(0);\r\n");
            }

            sb.Append("            return __row;\r\n        }\r\n\r\n");

            sb.Append("        static ").Append(className).Append(" global::AscNet.Common.Util.ITableRowParserUtf8<").Append(className)
              .Append(">.ParseRowUtf8(global::System.ReadOnlySpan<byte> __line, global::System.ReadOnlySpan<int> __colMap, global::AscNet.Common.Util.TableStringPool __stringPool, global::AscNet.Common.Util.TableListPool __listPool)\r\n        {\r\n");
            sb.Append("            ").Append(className).Append(" __row = new ").Append(className).Append("();\r\n");

            int intSlotCount = 0;
            int dblSlotCount = 0;
            int strSlotCount = 0;
            int[] memberSlots = new int[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                MemberType m = members[i];
                if (m.ColumnCount <= 1)
                    continue;

                string elemType;
                switch (m.Type)
                {
                    case InferredType.Int:
                        elemType = "int";
                        memberSlots[i] = intSlotCount++;
                        break;
                    case InferredType.Double:
                        elemType = "double";
                        memberSlots[i] = dblSlotCount++;
                        break;
                    default:
                        elemType = "string";
                        memberSlots[i] = strSlotCount++;
                        break;
                }
                sb.Append("            global::System.Collections.Generic.List<").Append(elemType).Append(">? __l").Append(i)
                  .Append(" = null; int __p").Append(i).Append(" = 0;\r\n");
            }

            sb.Append("            int __col = 0;\r\n");
            sb.Append("            int __pos = 0;\r\n");
            sb.Append("            while (__col < __colMap.Length)\r\n            {\r\n");
            sb.Append("                int __tab = __line.Slice(__pos).IndexOf((byte)'\\t');\r\n");
            sb.Append("                global::System.ReadOnlySpan<byte> __cell = __tab >= 0 ? __line.Slice(__pos, __tab) : __line.Slice(__pos);\r\n");
            sb.Append("                int __member = __colMap[__col];\r\n");
            sb.Append("                if (__member >= 0)\r\n                {\r\n");
            sb.Append("                    switch (__member)\r\n                    {\r\n");

            for (int i = 0; i < members.Count; i++)
            {
                MemberType m = members[i];
                sb.Append("                        case ").Append(i).Append(": ");
                if (m.ColumnCount > 1)
                {
                    switch (m.Type)
                    {
                        case InferredType.Int:
                            sb.Append("global::AscNet.Common.Util.TableReaderV2.AddIntCellUtf8(ref __l").Append(i).Append(", ref __p").Append(i).Append(", __cell, __listPool, ").Append(memberSlots[i]).Append("); break;\r\n");
                            break;
                        case InferredType.Double:
                            sb.Append("global::AscNet.Common.Util.TableReaderV2.AddDoubleCellUtf8(ref __l").Append(i).Append(", ref __p").Append(i).Append(", __cell, __listPool, ").Append(memberSlots[i]).Append("); break;\r\n");
                            break;
                        default:
                            sb.Append("global::AscNet.Common.Util.TableReaderV2.AddStringCellUtf8(ref __l").Append(i).Append(", ref __p").Append(i).Append(", __cell, __stringPool, __listPool, ").Append(memberSlots[i]).Append("); break;\r\n");
                            break;
                    }
                }
                else
                {
                    switch (m.Type)
                    {
                        case InferredType.Int:
                            sb.Append("if (!__cell.IsEmpty) __row.").Append(m.Name)
                              .Append(" = global::AscNet.Common.Util.TableReaderV2.ParseIntUtf8(__cell); break;\r\n");
                            break;
                        case InferredType.Double:
                            sb.Append("if (!__cell.IsEmpty) __row.").Append(m.Name)
                              .Append(" = global::AscNet.Common.Util.TableReaderV2.ParseDoubleUtf8(__cell); break;\r\n");
                            break;
                        default:
                            sb.Append("__row.").Append(m.Name)
                              .Append(" = __cell.IsEmpty ? string.Empty : __stringPool.InternUtf8(__cell); break;\r\n");
                            break;
                    }
                }
            }

            sb.Append("                    }\r\n                }\r\n");
            sb.Append("                if (__tab < 0) break;\r\n");
            sb.Append("                __pos += __tab + 1;\r\n");
            sb.Append("                __col++;\r\n            }\r\n");

            for (int i = 0; i < members.Count; i++)
            {
                MemberType m = members[i];
                if (m.ColumnCount <= 1)
                    continue;

                string finishMethod = m.Type switch
                {
                    InferredType.Int => "FinishIntList",
                    InferredType.Double => "FinishDoubleList",
                    _ => "FinishStringList"
                };
                string elemType = m.Type switch
                {
                    InferredType.Int => "int",
                    InferredType.Double => "double",
                    _ => "string"
                };
                sb.Append("            if (__l").Append(i).Append(" is not null) __row.").Append(m.Name).Append(" = __listPool.").Append(finishMethod).Append("(__l").Append(i)
                  .Append("); else __row.").Append(m.Name)
                  .Append(" = new global::System.Collections.Generic.List<").Append(elemType).Append(">(0);\r\n");
            }

            sb.Append("            return __row;\r\n        }\r\n");
        }

        private static bool TryExtractNamespaceSuffix(string path, out string ns)
        {
            string normalizedDir = (Path.GetDirectoryName(path) ?? string.Empty).Replace('\\', '/');

            const string resourcesTablePrefix = "/Resources/table/";
            int idx = normalizedDir.LastIndexOf(resourcesTablePrefix, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                ns = normalizedDir.Substring(idx + "/Resources/table".Length).Replace('/', '.');
                return true;
            }

            if (normalizedDir.EndsWith("/Resources/table", StringComparison.OrdinalIgnoreCase)
                || normalizedDir.Equals("Resources/table", StringComparison.OrdinalIgnoreCase))
            {
                ns = string.Empty;
                return true;
            }

            if (normalizedDir.StartsWith("Resources/table/", StringComparison.OrdinalIgnoreCase))
            {
                ns = normalizedDir.Substring("Resources/table".Length).Replace('/', '.');
                return true;
            }

            const string tablePrefix = "/table/";
            idx = normalizedDir.LastIndexOf(tablePrefix, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                ns = normalizedDir.Substring(idx + "/table".Length).Replace('/', '.');
                return true;
            }

            if (normalizedDir.EndsWith("/table", StringComparison.OrdinalIgnoreCase)
                || normalizedDir.Equals("table", StringComparison.OrdinalIgnoreCase))
            {
                ns = string.Empty;
                return true;
            }

            if (normalizedDir.StartsWith("table/", StringComparison.OrdinalIgnoreCase))
            {
                ns = normalizedDir.Substring("table".Length).Replace('/', '.');
                return true;
            }

            ns = string.Empty;
            return false;
        }

        private static string ExtractRelativeResourcePath(string path)
        {
            string normalizedPath = path.Replace('\\', '/');

            const string resourcesSegment = "/Resources/";
            int idx = normalizedPath.LastIndexOf(resourcesSegment, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return normalizedPath.Substring(idx + resourcesSegment.Length);

            if (normalizedPath.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase))
                return normalizedPath.Substring("Resources/".Length);

            const string tableSegment = "/table/";
            idx = normalizedPath.LastIndexOf(tableSegment, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return normalizedPath.Substring(idx + 1);

            return normalizedPath;
        }

        private enum InferredType : byte
        {
            None,
            Int,
            Double,
            String
        }

        private sealed class MemberType(string name)
        {
            public string Name { get; } = name;
            public InferredType Type { get; set; }
            public bool Nullable { get; set; }
            public int ColumnCount { get; set; }
        }

        private enum ResultKind : byte
        {
            Generated,
            Empty,
            Error
        }

        private readonly struct TableGenerationResult : IEquatable<TableGenerationResult>
        {
            public ResultKind Kind { get; }
            public string Path { get; }
            public string? HintName { get; }
            public string? SourceText { get; }
            public string? ErrorMessage { get; }

            private TableGenerationResult(ResultKind kind, string path, string? hintName, string? sourceText, string? errorMessage)
            {
                Kind = kind;
                Path = path;
                HintName = hintName;
                SourceText = sourceText;
                ErrorMessage = errorMessage;
            }

            public static TableGenerationResult Generated(string path, string hintName, string sourceText) =>
                new(ResultKind.Generated, path, hintName, sourceText, null);

            public static TableGenerationResult Empty(string path) =>
                new(ResultKind.Empty, path, null, null, null);

            public static TableGenerationResult Error(string path, string errorMessage) =>
                new(ResultKind.Error, path, null, null, errorMessage);

            public bool Equals(TableGenerationResult other) =>
                Kind == other.Kind
                && string.Equals(Path, other.Path, StringComparison.Ordinal)
                && string.Equals(HintName, other.HintName, StringComparison.Ordinal)
                && string.Equals(SourceText, other.SourceText, StringComparison.Ordinal)
                && string.Equals(ErrorMessage, other.ErrorMessage, StringComparison.Ordinal);

            public override bool Equals(object? obj) => obj is TableGenerationResult other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = (int)Kind;
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(Path);
                    hash = (hash * 397) ^ (HintName is null ? 0 : StringComparer.Ordinal.GetHashCode(HintName));
                    hash = (hash * 397) ^ (SourceText is null ? 0 : StringComparer.Ordinal.GetHashCode(SourceText));
                    hash = (hash * 397) ^ (ErrorMessage is null ? 0 : StringComparer.Ordinal.GetHashCode(ErrorMessage));
                    return hash;
                }
            }
        }
    }
}
