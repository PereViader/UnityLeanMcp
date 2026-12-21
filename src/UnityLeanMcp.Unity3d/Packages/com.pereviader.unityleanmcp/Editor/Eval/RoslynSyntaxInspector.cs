using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;

namespace UnityLeanMcp
{
    internal static class RoslynSyntaxInspector
    {
        internal static readonly string[] DefaultUsingNamespaces =
        {
            "System",
            "System.Collections.Generic",
            "System.Linq",
            "UnityEngine",
            "UnityEditor",
            "UnityLeanMcp"
        };

        internal static object ParseSyntaxTree(string sourceCode)
        {
            MethodInfo parseTextMethod = RoslynReflectionHost.ParseTextMethod;
            if (parseTextMethod == null) return null;

            object[] template = RoslynReflectionHost.ParseTextDefaultArgsTemplate
                ?? RoslynReflectionHost.BuildDefaultArgumentTemplate(parseTextMethod);
            return parseTextMethod.Invoke(null, RoslynReflectionHost.CreateInvocationArguments(template, sourceCode));
        }

        internal static bool ExtractUsingDirectives(string sourceCode, out List<string> usings, out string methodBody)
        {
            usings = new List<string>();
            methodBody = sourceCode ?? "";

            if (string.IsNullOrWhiteSpace(sourceCode) ||
                sourceCode.IndexOf("using", StringComparison.Ordinal) < 0 ||
                !RoslynReflectionHost.GetSupportStatus().IsSupported)
            {
                return false;
            }

            try
            {
                object syntaxTree = ParseSyntaxTree(sourceCode);
                object root = GetSyntaxTreeRoot(syntaxTree);
                MethodInfo descMethod = GetDescendantNodesMethod(root);
                if (descMethod == null)
                {
                    return false;
                }

                object[] descArgs = GetDescendantNodesInvokeArgs(descMethod);
                var nodes = (System.Collections.IEnumerable)descMethod.Invoke(root, descArgs);
                if (nodes == null)
                {
                    return false;
                }

                var spansToRemove = new List<(int start, int length, string text)>();
                Type usingDirectiveType = RoslynReflectionHost.UsingDirectiveSyntaxType;
                PropertyInfo spanProp = RoslynReflectionHost.SyntaxNodeSpanProperty;
                PropertyInfo startProp = RoslynReflectionHost.TextSpanStartProperty;
                PropertyInfo lengthProp = RoslynReflectionHost.TextSpanLengthProperty;

                foreach (var node in nodes)
                {
                    if (node == null) continue;
                    Type nodeType = node.GetType();
                    if (usingDirectiveType != null ? nodeType != usingDirectiveType : nodeType.Name != "UsingDirectiveSyntax") continue;

                    if (spanProp == null) spanProp = nodeType.GetProperty("Span");
                    if (spanProp != null)
                    {
                        object span = spanProp.GetValue(node, null);
                        if (startProp == null) startProp = span.GetType().GetProperty("Start");
                        if (lengthProp == null) lengthProp = span.GetType().GetProperty("Length");
                        int start = (int)startProp.GetValue(span, null);
                        int length = (int)lengthProp.GetValue(span, null);
                        string directiveText = node.ToString().Trim();
                        if (!string.IsNullOrEmpty(directiveText))
                        {
                            spansToRemove.Add((start, length, directiveText));
                        }
                    }
                }

                if (spansToRemove.Count == 0)
                {
                    return false;
                }

                spansToRemove.Sort((a, b) => a.start.CompareTo(b.start));
                var chars = sourceCode.ToCharArray();
                foreach (var (start, length, text) in spansToRemove)
                {
                    usings.Add(text);
                    int end = Math.Min(start + length, chars.Length);
                    for (int i = start; i < end; i++)
                    {
                        if (chars[i] != '\r' && chars[i] != '\n')
                        {
                            chars[i] = ' ';
                        }
                    }
                }

                methodBody = new string(chars);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"UnityLeanMcp: Roslyn AST using extraction failed: {ex}");
                return false;
            }
        }

        internal static bool HasTopLevelValueReturn(string sourceCode, bool alreadyCleaned = false)
        {
            if (string.IsNullOrWhiteSpace(sourceCode) ||
                sourceCode.IndexOf("return", StringComparison.Ordinal) < 0 ||
                !RoslynReflectionHost.GetSupportStatus().IsSupported)
            {
                return false;
            }

            try
            {
                string cleanBody;
                if (alreadyCleaned)
                {
                    cleanBody = sourceCode;
                }
                else
                {
                    ExtractUsingDirectives(sourceCode, out _, out cleanBody);
                    if (cleanBody.IndexOf("return", StringComparison.Ordinal) < 0)
                    {
                        return false;
                    }
                }

                const string probeMethodName = "__UnityLeanMcp_TopLevelProbe";
                string probeSource = "class __Probe { async System.Threading.Tasks.Task<object> " + probeMethodName + "() {\n" + cleanBody + "\n} }";

                object syntaxTree = ParseSyntaxTree(probeSource);
                object root = GetSyntaxTreeRoot(syntaxTree);
                MethodInfo descMethod = GetDescendantNodesMethod(root);
                if (descMethod == null) return false;

                object[] descArgs = GetDescendantNodesInvokeArgs(descMethod);
                var nodes = (System.Collections.IEnumerable)descMethod.Invoke(root, descArgs);
                if (nodes == null) return false;

                Type returnStmtType = RoslynReflectionHost.ReturnStatementSyntaxType;
                Type methodDeclType = RoslynReflectionHost.MethodDeclarationSyntaxType;
                Type simpleLambdaType = RoslynReflectionHost.SimpleLambdaExpressionSyntaxType;
                Type parenLambdaType = RoslynReflectionHost.ParenthesizedLambdaExpressionSyntaxType;
                Type anonMethodType = RoslynReflectionHost.AnonymousMethodExpressionSyntaxType;
                Type localFuncType = RoslynReflectionHost.LocalFunctionStatementSyntaxType;

                PropertyInfo parentProp = RoslynReflectionHost.SyntaxNodeParentProperty;
                PropertyInfo exprProp = RoslynReflectionHost.ReturnStatementExpressionProperty;
                PropertyInfo idProp = RoslynReflectionHost.MethodDeclarationIdentifierProperty;

                foreach (var node in nodes)
                {
                    if (node == null) continue;
                    Type nodeType = node.GetType();
                    if (returnStmtType != null ? nodeType != returnStmtType : nodeType.Name != "ReturnStatementSyntax") continue;

                    if (parentProp == null) parentProp = nodeType.GetProperty("Parent");
                    object cur = parentProp != null ? parentProp.GetValue(node, null) : null;
                    bool inNestedFunction = false;

                    while (cur != null)
                    {
                        Type curType = cur.GetType();
                        if (methodDeclType != null ? curType == methodDeclType : curType.Name == "MethodDeclarationSyntax")
                        {
                            if (idProp == null) idProp = curType.GetProperty("Identifier");
                            var idVal = idProp != null ? idProp.GetValue(cur, null) : null;
                            if (idVal != null && idVal.ToString() == probeMethodName)
                            {
                                break;
                            }
                            inNestedFunction = true;
                            break;
                        }
                        if (IsNestedFunctionType(curType, simpleLambdaType, parenLambdaType, anonMethodType, localFuncType))
                        {
                            inNestedFunction = true;
                            break;
                        }
                        cur = parentProp.GetValue(cur, null);
                    }

                    if (inNestedFunction) continue;

                    if (exprProp == null) exprProp = nodeType.GetProperty("Expression");
                    object expr = exprProp != null ? exprProp.GetValue(node, null) : null;
                    if (expr != null)
                    {
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"UnityLeanMcp: Failed to inspect snippet returns: {ex}");
                return false;
            }
        }

        internal static string BuildEvalSource(string methodBody, bool isVoid, List<string> userUsings = null)
        {
            var sb = new StringBuilder();
            var importedNamespaces = new HashSet<string>(StringComparer.Ordinal);

            if (userUsings != null && userUsings.Count > 0)
            {
                foreach (var u in userUsings)
                {
                    if (string.IsNullOrWhiteSpace(u))
                    {
                        continue;
                    }

                    sb.AppendLine(u);
                    if (TryExtractImportedNamespace(u, out var ns))
                    {
                        importedNamespaces.Add(ns);
                    }
                }
            }

            foreach (var defaultNs in DefaultUsingNamespaces)
            {
                if (!importedNamespaces.Contains(defaultNs))
                {
                    sb.Append("using ");
                    sb.Append(defaultNs);
                    sb.AppendLine(";");
                }
            }

            sb.AppendLine();
            sb.AppendLine("public static class __UnityLeanMcpEvalRunner");
            sb.AppendLine("{");
            if (isVoid)
            {
                sb.AppendLine("    public static async System.Threading.Tasks.Task Execute(System.Threading.CancellationToken cancellationToken)");
            }
            else
            {
                sb.AppendLine("    public static async System.Threading.Tasks.Task<object> Execute(System.Threading.CancellationToken cancellationToken)");
            }
            sb.AppendLine("    {");
            sb.AppendLine("#line 1 \"eval\"");
            sb.AppendLine(methodBody);
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        internal static bool TryExtractImportedNamespace(string directive, out string normalizedNamespace)
        {
            normalizedNamespace = null;
            if (string.IsNullOrWhiteSpace(directive))
            {
                return false;
            }

            string cleaned = StripDirectiveComments(directive).Trim();
            if (cleaned.Length == 0 || cleaned[cleaned.Length - 1] != ';')
            {
                return false;
            }

            cleaned = cleaned.Substring(0, cleaned.Length - 1).Trim();
            if (cleaned.Length == 0 || cleaned.IndexOf('=') >= 0)
            {
                return false;
            }

            TryConsumeLeadingKeyword(cleaned, "global", out cleaned);
            if (!TryConsumeLeadingKeyword(cleaned, "using", out cleaned))
            {
                return false;
            }

            if (TryConsumeLeadingKeyword(cleaned, "static", out _))
            {
                return false;
            }

            var compactBuilder = new StringBuilder(cleaned.Length);
            for (int i = 0; i < cleaned.Length; i++)
            {
                if (!char.IsWhiteSpace(cleaned[i]))
                {
                    compactBuilder.Append(cleaned[i]);
                }
            }

            string ns = compactBuilder.ToString();
            if (ns.StartsWith("global::", StringComparison.Ordinal))
            {
                ns = ns.Substring("global::".Length);
            }

            if (ns.IndexOf('@') >= 0)
            {
                string[] segments = ns.Split('.');
                for (int i = 0; i < segments.Length; i++)
                {
                    if (segments[i].Length > 1 && segments[i][0] == '@')
                    {
                        segments[i] = segments[i].Substring(1);
                    }
                }

                ns = string.Join(".", segments);
            }

            if (string.IsNullOrEmpty(ns))
            {
                return false;
            }

            normalizedNamespace = ns;
            return true;
        }

        private static object GetSyntaxTreeRoot(object syntaxTree)
        {
            if (syntaxTree == null) return null;
            MethodInfo getRoot = RoslynReflectionHost.GetRootMethod;
            if (getRoot != null)
            {
                return getRoot.Invoke(syntaxTree, RoslynReflectionHost.GetRootInvokeArgs);
            }

            MethodInfo getRootMethod = syntaxTree.GetType().GetMethod("GetRoot", new Type[] { typeof(CancellationToken) });
            if (getRootMethod == null)
            {
                foreach (var m in syntaxTree.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name == "GetRoot" && m.GetParameters().Length <= 1)
                    {
                        getRootMethod = m;
                        break;
                    }
                }
            }
            if (getRootMethod == null) return null;
            return getRootMethod.GetParameters().Length == 0
                ? getRootMethod.Invoke(syntaxTree, null)
                : getRootMethod.Invoke(syntaxTree, new object[] { default(CancellationToken) });
        }

        private static MethodInfo GetDescendantNodesMethod(object root)
        {
            if (root == null) return null;
            if (RoslynReflectionHost.DescendantNodesMethod != null)
            {
                return RoslynReflectionHost.DescendantNodesMethod;
            }

            MethodInfo descMethod = null;
            foreach (var m in root.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == "DescendantNodes" && m.GetParameters().Length == 2)
                {
                    descMethod = m;
                    break;
                }
            }
            if (descMethod == null)
            {
                foreach (var m in root.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name == "DescendantNodes" && m.GetParameters().Length == 0)
                    {
                        descMethod = m;
                        break;
                    }
                }
            }
            return descMethod;
        }

        private static object[] GetDescendantNodesInvokeArgs(MethodInfo descMethod)
        {
            if (ReferenceEquals(descMethod, RoslynReflectionHost.DescendantNodesMethod))
            {
                return RoslynReflectionHost.DescendantNodesInvokeArgs;
            }

            return descMethod.GetParameters().Length == 2 ? new object[] { null, false } : null;
        }

        private static bool IsNestedFunctionType(
            Type curType,
            Type simpleLambdaType,
            Type parenLambdaType,
            Type anonMethodType,
            Type localFuncType)
        {
            if (simpleLambdaType != null && parenLambdaType != null && anonMethodType != null && localFuncType != null)
            {
                return curType == simpleLambdaType ||
                    curType == parenLambdaType ||
                    curType == anonMethodType ||
                    curType == localFuncType;
            }

            string pName = curType.Name;
            return pName == "SimpleLambdaExpressionSyntax" ||
                pName == "ParenthesizedLambdaExpressionSyntax" ||
                pName == "AnonymousMethodExpressionSyntax" ||
                pName == "LocalFunctionStatementSyntax";
        }

        private static string StripDirectiveComments(string text)
        {
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '/' && i + 1 < text.Length)
                {
                    char next = text[i + 1];
                    if (next == '/')
                    {
                        i += 2;
                        while (i < text.Length && text[i] != '\r' && text[i] != '\n')
                        {
                            i++;
                        }

                        sb.Append(' ');
                        if (i < text.Length)
                        {
                            sb.Append(text[i]);
                        }

                        continue;
                    }

                    if (next == '*')
                    {
                        i += 2;
                        while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                        {
                            i++;
                        }

                        if (i + 1 < text.Length)
                        {
                            i++;
                        }

                        sb.Append(' ');
                        continue;
                    }
                }

                sb.Append(c);
            }

            return sb.ToString();
        }

        private static bool TryConsumeLeadingKeyword(string text, string keyword, out string remainder)
        {
            remainder = text;
            if (!text.StartsWith(keyword, StringComparison.Ordinal))
            {
                return false;
            }

            if (text.Length == keyword.Length || !char.IsWhiteSpace(text[keyword.Length]))
            {
                return false;
            }

            remainder = text.Substring(keyword.Length).TrimStart();
            return true;
        }
    }
}
