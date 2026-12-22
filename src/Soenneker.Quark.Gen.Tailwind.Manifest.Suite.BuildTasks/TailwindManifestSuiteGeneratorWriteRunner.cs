using Microsoft.Extensions.Logging;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Quark.Gen.Tailwind.Manifest.Suite.BuildTasks.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.PooledStringBuilders;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Quark.Gen.Tailwind.Manifest.Suite.BuildTasks;

/// <inheritdoc cref="ITailwindManifestSuiteGeneratorWriteRunner" />
public sealed partial class TailwindManifestSuiteGeneratorWriteRunner : ITailwindManifestSuiteGeneratorWriteRunner
{
    private const string _suiteManifestFileName = "quark-suite-tailwind-manifest.txt";
    private static readonly string[] _responsivePrefixes = ["", "sm:", "md:", "lg:", "xl:", "2xl:"];
    private static readonly List<string> _emptyArguments = [];

    [GeneratedRegex(
        @"\[(?<attr>[^\]]*TailwindPrefix[^\]]*)\]\s*(?:(?:public|internal|private|protected)\s+)?(?:sealed\s+)?class\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\b(?<after>[^{]*)\{",
        RegexOptions.Singleline)]
    private static partial Regex ClassWithAttrRegex();

    [GeneratedRegex(@"TailwindPrefix\s*\(\s*""(?<prefix>[^""]+)""(?:\s*,\s*Responsive\s*=\s*(?<resp>true|false))?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TailwindPrefixArgsRegex();

    [GeneratedRegex(@"public\s+(?<type>[A-Za-z_][A-Za-z0-9_]*)\s+(?<prop>[A-Za-z_][A-Za-z0-9_]*)\s*=>\s*(?<method>Chain[A-Za-z]*)\s*\(\s*(?<args>[^;]*)\)\s*;",
        RegexOptions.Singleline)]
    private static partial Regex ChainPropRegex();

    [GeneratedRegex(@"\b(?:class|Class)\s*=\s*""[^""]+""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RazorClassAttributeRegex();

    [GeneratedRegex(@"AppendClass\s*\(\s*ref\s+[A-Za-z_][A-Za-z0-9_]*\s*,\s*""(?:[^""\\]|\\.)*""\s*\)", RegexOptions.Singleline)]
    private static partial Regex AppendClassLiteralRegex();

    [GeneratedRegex(@"(?<!@)""(?:[^""\\]|\\.)*""", RegexOptions.Singleline)]
    private static partial Regex RegularStringLiteralRegex();

    [GeneratedRegex("@\"(?:[^\"]|\"\")*\"", RegexOptions.Singleline)]
    private static partial Regex VerbatimStringLiteralRegex();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CStyleCommentRegex();

    [GeneratedRegex(@"//.*?$", RegexOptions.Multiline)]
    private static partial Regex CppStyleCommentRegex();

    [GeneratedRegex(@"@\*.*?\*@", RegexOptions.Singleline)]
    private static partial Regex RazorCommentRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlCommentRegex();

    private static readonly HashSet<string> StandaloneClassTokens = new(StringComparer.Ordinal)
    {
        "absolute", "block", "container", "contents", "disabled", "dropend", "fixed", "flex", "grid", "group", "hidden", "inline",
        "italic", "outline", "peer", "preview", "relative", "ring", "shadow", "show", "sr-only", "static", "sticky", "truncate",
        "underline", "visible", "invisible"
    };

    private static readonly HashSet<string> IgnoredRuntimeClassTokens = new(StringComparer.Ordinal)
    {
        "xs", "sm", "md", "lg", "xl", "2xl"
    };

    private static readonly SearchValues<char> _invalidTokenChars = SearchValues.Create("{};,");
    private static readonly SearchValues<char> _standaloneTokenSpecialChars = SearchValues.Create("-:/[]()!._");
    private static readonly SearchValues<char> _validTailwindFirstChar = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ![-:@");

    private readonly ILogger<TailwindManifestSuiteGeneratorWriteRunner> _logger;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;

    public TailwindManifestSuiteGeneratorWriteRunner(ILogger<TailwindManifestSuiteGeneratorWriteRunner> logger, IFileUtil fileUtil,
        IDirectoryUtil directoryUtil)
    {
        _logger = logger;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
    }

    public async ValueTask<int> Run(string[] args, CancellationToken cancellationToken)
    {
        Dictionary<string, string> map = ParseArgs(args);

        if (!map.TryGetValue("--projectDir", out string? projectDir) || projectDir.IsNullOrWhiteSpace())
            return Fail("Missing required --projectDir");

        projectDir = NormalizeFullPath(projectDir);

        string outputPath = map.TryGetValue("--manifestOutput", out string? manifestOutput) && manifestOutput.HasContent()
            ? NormalizeFullPath(manifestOutput)
            : Path.Combine(projectDir, "tailwind", _suiteManifestFileName);

        string? outputDir = Path.GetDirectoryName(outputPath);

        if (outputDir.HasContent())
            await _directoryUtil.Create(outputDir, log: false, cancellationToken)
                                .NoSync();

        _logger.LogInformation("Starting suite Tailwind manifest generation for project {ProjectDir}.", projectDir);

        await GenerateInlineManifest(projectDir, outputPath, cancellationToken)
            .NoSync();

        _logger.LogInformation("Completed suite Tailwind manifest generation for project {ProjectDir}.", projectDir);
        return 0;
    }

    private async Task GenerateInlineManifest(string sourceRoot, string outputPath, CancellationToken cancellationToken)
    {
        if (!await _directoryUtil.Exists(sourceRoot, cancellationToken)
                                 .NoSync())
        {
            _logger.LogWarning("Skipping missing source root {SourceRoot}.", sourceRoot);
            return;
        }

        _logger.LogInformation("Scanning suite source root {SourceRoot} for Tailwind classes.", sourceRoot);

        var uniqueLines = new HashSet<string>(StringComparer.Ordinal);
        var totalFilesScanned = 0;
        var tailwindPrefixClasses = 0;
        var componentCodeClasses = 0;
        var razorClasses = 0;
        Dictionary<string, Type> runtimeRoots = RuntimeRoots.Value;

        const int batchSize = 8;
        var pendingReads = new Task<string?>[batchSize];
        var pendingFiles = new (string File, bool IsRazor)[batchSize];
        var pendingCount = 0;

        async ValueTask ProcessPending()
        {
            // Bound retained source text and overlap reads while preserving processing order.
            for (var index = 0; index < pendingCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? text = await pendingReads[index].NoSync();
                if (text is null)
                    continue;
                (string file, bool isRazor) = pendingFiles[index];
                if (isRazor)
                    ProcessRazorFile(file, text, uniqueLines, runtimeRoots, ref razorClasses);
                else
                    ProcessCsFile(file, text, uniqueLines, runtimeRoots, ref tailwindPrefixClasses, ref componentCodeClasses);
            }
            Array.Clear(pendingReads, 0, pendingCount);
            Array.Clear(pendingFiles, 0, pendingCount);
            pendingCount = 0;
        }

        try
        {
            foreach (string file in ProjectFileEnumerator.EnumerateByExtensions(sourceRoot, [".cs", ".razor"], cancellationToken))
            {
                if (IsExcluded(file))
                    continue;

                cancellationToken.ThrowIfCancellationRequested();
                totalFilesScanned++;
                bool isRazor = Path.GetExtension(file.AsSpan()).Equals(".razor", StringComparison.OrdinalIgnoreCase);
                pendingFiles[pendingCount] = (file, isRazor);
                pendingReads[pendingCount++] = TryReadFile(file, isRazor, cancellationToken).AsTask();
                if (pendingCount == batchSize)
                    await ProcessPending().NoSync();
            }
            if (pendingCount != 0)
                await ProcessPending().NoSync();
        }
        finally
        {
            // Observe all in-flight reads even when enumeration or parsing fails.
            if (pendingCount != 0)
                await Task.WhenAll(new ReadOnlySpan<Task>(pendingReads, 0, pendingCount)).NoSync();
        }

        var final = new List<string>(uniqueLines);
        final.Sort(StringComparer.Ordinal);

        _logger.LogInformation(
            "Suite Tailwind manifest scan complete: {FileCount} files scanned, {ClassCount} class names (TailwindPrefix={TailwindPrefixCount}, ComponentCode={ComponentCodeCount}, Razor={RazorCount}), output {OutputPath}.",
            totalFilesScanned, final.Count, tailwindPrefixClasses, componentCodeClasses, razorClasses, outputPath);

        if (final.Count > 0 && _logger.IsEnabled(LogLevel.Information))
        {
            int sampleCount = Math.Min(15, final.Count);
            _logger.LogInformation("Sample class names: {SampleClasses}", string.Join(", ", System.Runtime.InteropServices.CollectionsMarshal.AsSpan(final)[..sampleCount]));
        }

        var sb = new PooledStringBuilder(4096);
        sb.AppendLine("# Auto-generated by Soenneker.Quark.Gen.Tailwind.Manifest.Suite.BuildTasks");
        sb.AppendLine("# Do not edit manually. Class names for Tailwind @source to scan.");

        foreach (string line in final)
            sb.AppendLine(line);

        string contents = sb.ToStringAndDispose();
        if (await _fileUtil.Exists(outputPath, cancellationToken).NoSync() &&
            string.Equals(await _fileUtil.Read(outputPath, log: false, cancellationToken).NoSync(), contents, StringComparison.Ordinal))
            return;

        _logger.LogInformation("Writing suite Tailwind manifest to {OutputPath}.", outputPath);
        await _fileUtil.WriteAtomically(outputPath, contents, cancellationToken: cancellationToken)
                       .NoSync();
    }

    private async ValueTask<string?> TryReadFile(string file, bool isRazor, CancellationToken cancellationToken)
    {
        try
        {
            string text = await _fileUtil.Read(file, log: false, cancellationToken)
                                         .NoSync();
            return isRazor ? StripRazorComments(text) : StripComments(text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Failed to read {Kind} file {File}", isRazor ? "razor" : "source", file);
            return null;
        }
    }

    private void ProcessCsFile(string file, string text, HashSet<string> uniqueLines, Dictionary<string, Type> runtimeRoots,
        ref int tailwindPrefixClasses, ref int componentCodeClasses)
    {
        for (Match match = ClassWithAttrRegex().Match(text); match.Success; match = match.NextMatch())
        {
            string attrBlob = match.Groups["attr"].Value;
            Match attrMatch = TailwindPrefixArgsRegex()
                .Match(attrBlob);

            if (!attrMatch.Success)
                continue;

            string prefix = attrMatch.Groups["prefix"].Value;
            bool responsive = !attrMatch.Groups["resp"].Success || !bool.TryParse(attrMatch.Groups["resp"].Value, out bool parsedResponsive) ||
                              parsedResponsive;

            string className = match.Groups["name"].Value;
            int braceIdx = match.Index + match.Length - 1;
            string? body = TryGetClassBody(text, braceIdx);

            if (body is null)
                continue;

            var classNames = new HashSet<string>(StringComparer.Ordinal);

            for (Match propMatch = ChainPropRegex().Match(body); propMatch.Success; propMatch = propMatch.NextMatch())
            {
                string typeName = propMatch.Groups["type"].Value;

                if (!string.Equals(typeName, className, StringComparison.Ordinal))
                    continue;

                string prop = propMatch.Groups["prop"].Value;
                string method = propMatch.Groups["method"].Value;
                ReadOnlySpan<char> argsText = propMatch.Groups["args"].ValueSpan;

                List<string> argsList = SplitArguments(argsText);
                string? classValue = ResolveClassName(prefix, method, argsList, prop);

                if (classValue.HasContent())
                    classNames.Add(classValue);
            }

            if (classNames.Count == 0)
                continue;

            int added = AddManifestClasses(uniqueLines, classNames, responsive);
            tailwindPrefixClasses += added;

            LogClasses("[TailwindPrefix]", file, classNames, added, prefix, responsive, className);
        }

        AddFluentInvocationClasses(file, text, runtimeRoots, uniqueLines, ref componentCodeClasses);
    }

    private void ProcessRazorFile(string file, string text, HashSet<string> uniqueLines, Dictionary<string, Type> runtimeRoots, ref int razorClasses)
    {
        var classNames = new HashSet<string>(StringComparer.Ordinal);

        if (text.Contains('"'))
        {
            foreach (ValueMatch match in RazorClassAttributeRegex().EnumerateMatches(text))
            {
                ReadOnlySpan<char> attribute = text.AsSpan(match.Index, match.Length);
                AddClassTokens(classNames, attribute[(attribute.IndexOf('"') + 1)..^1]);
            }

            foreach (ValueMatch match in AppendClassLiteralRegex().EnumerateMatches(text))
            {
                ReadOnlySpan<char> call = text.AsSpan(match.Index, match.Length);
                AddClassTokens(classNames, call[(call.IndexOf('"') + 1)..call.LastIndexOf('"')]);
            }

            AddGeneralClassStrings(classNames, text);
        }

        if (classNames.Count > 0)
        {
            int added = AddManifestClasses(uniqueLines, classNames, responsive: false);
            razorClasses += added;

            LogClasses("[Razor]", file, classNames, added);
        }

        AddFluentInvocationClasses(file, text, runtimeRoots, uniqueLines, ref razorClasses);
    }

    private void AddFluentInvocationClasses(string file, string text, Dictionary<string, Type> runtimeRoots, HashSet<string> uniqueLines, ref int count)
    {
        var classNames = new HashSet<string>(StringComparer.Ordinal);
        List<string>? classes = null;
        foreach ((string root, List<ChainSegment> segments, int start) in EnumerateFluentChains(text, runtimeRoots))
        {
            WarnForNonLiteralTokens(file, text, root, segments, start, runtimeRoots, Console.Out);
            if (!TryEvaluateRuntimeChain(runtimeRoots, root, segments, ref classes, out _))
                continue;

            foreach (string className in classes!)
                classNames.Add(className);
        }

        if (classNames.Count == 0)
            return;

        int added = AddManifestClasses(uniqueLines, classNames, responsive: false);
        count += added;
        LogClasses("[Fluent]", file, classNames, added);
    }

    private static void WarnForNonLiteralTokens(string file, string text, string root, List<ChainSegment> segments, int start,
        Dictionary<string, Type> runtimeRoots, TextWriter warningWriter)
    {
        if (!TryResolveRuntimeRoot(runtimeRoots, root, segments, out _, out _))
            return;

        foreach (ChainSegment segment in segments)
        {
            if (!string.Equals(segment.Name, "Token", StringComparison.Ordinal) || segment.Args.Count == 0 ||
                ParseQuotedTokenLiteral(segment.Args[0]) is not null)
                continue;

            int line = 1 + text.AsSpan(0, start).Count('\n');

            string expression = segment.Args[0].Trim().Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
            warningWriter.WriteLine($"{file}({line},1): warning QTW001: Tailwind class was not generated because Token({expression}) is not a string literal. Use a literal token or a static Tailwind class backed by CSS variables.");
        }
    }

    private static readonly Lazy<Dictionary<string, Type>> RuntimeRoots = new(CollectRuntimeFluentRoots);

    private static Dictionary<string, Type> CollectRuntimeFluentRoots() => BuilderRegistry.Roots;

    private static bool TryEvaluateRuntimeChain(Dictionary<string, Type> runtimeRoots, string root, List<ChainSegment> segments, ref List<string>? classes,
        out Type? builderType)
    {
        classes?.Clear();
        builderType = null;

        if (!TryEvaluateRuntimeChainObject(runtimeRoots, root, segments, out object? value) || value is not ICssBuilder builder)
            return false;

        builderType = builder.GetType();

        string classValue = builder.ToClass();
        SplitClassList(classValue, classes ??= new List<string>());
        return classes.Count > 0;
    }

    private static bool TryEvaluateRuntimeChainObject(Dictionary<string, Type> runtimeRoots, string root, List<ChainSegment> segments, out object? value)
    {
        value = null;

        if (!TryResolveRuntimeRoot(runtimeRoots, root, segments, out Type? rootType, out int segmentStart))
            return false;

        object current = rootType;

        for (int i = segmentStart; i < segments.Count; i++)
        {
            ChainSegment segment = segments[i];

            if (current is Type staticType)
            {
                if (TryResolveStaticSegment(staticType, segment, out object? nextStatic))
                {
                    current = nextStatic!;
                    continue;
                }

                return false;
            }

            Type instanceType = current.GetType();

            if (TryResolveInstanceSegment(current, instanceType, segment, out object? nextInstance))
            {
                current = nextInstance!;
                continue;
            }

            return false;
        }

        value = current;
        return true;
    }

    private static bool TryResolveRuntimeRoot(Dictionary<string, Type> runtimeRoots, string root, List<ChainSegment> segments, out Type rootType, out int segmentStart)
    {
        if (runtimeRoots.TryGetValue(root, out Type? directRootType))
        {
            rootType = directRootType;
            segmentStart = 0;
            return true;
        }

        if (string.Equals(root, "Quark", StringComparison.Ordinal) && segments.Count > 1 && segments[0].Args.Count == 0 &&
            runtimeRoots.TryGetValue(segments[0].Name, out Type? quarkRootType))
        {
            rootType = quarkRootType;
            segmentStart = 1;
            return true;
        }

        if (string.Equals(root, "Soenneker", StringComparison.Ordinal) && segments.Count > 2 && segments[0].Args.Count == 0 &&
            string.Equals(segments[0].Name, "Quark", StringComparison.Ordinal) && segments[1].Args.Count == 0 &&
            runtimeRoots.TryGetValue(segments[1].Name, out Type? namespaceQualifiedRootType))
        {
            rootType = namespaceQualifiedRootType;
            segmentStart = 2;
            return true;
        }

        rootType = null!;
        segmentStart = 0;
        return false;
    }

    private static bool TryResolveStaticSegment(Type type, ChainSegment segment, out object? value)
    {
        value = null;

        if (segment.Args.Count == 0)
        {
            Type? nestedType = BuilderRegistry.Methods(type)?.Type.GetNestedType(segment.Name, BindingFlags.Public);

            if (nestedType is not null)
            {
                value = nestedType;
                return true;
            }

            PropertyInfo? property = GetNearestProperty(type, segment.Name, BindingFlags.Public | BindingFlags.Static);

            if (property?.GetMethod is not null)
            {
                value = property.GetValue(null);
                return value is not null;
            }
        }

        return TryInvokeMethod(null, type, segment, BindingFlags.Public | BindingFlags.Static, out value);
    }

    private static bool TryResolveInstanceSegment(object instance, Type type, ChainSegment segment, out object? value)
    {
        value = null;

        if (segment.Args.Count == 0)
        {
            PropertyInfo? property = GetNearestProperty(type, segment.Name, BindingFlags.Public | BindingFlags.Instance);

            if (property?.GetMethod is not null)
            {
                value = property.GetValue(instance);
                return value is not null;
            }
        }

        return TryInvokeMethod(instance, type, segment, BindingFlags.Public | BindingFlags.Instance, out value);
    }

    private static bool TryInvokeMethod(object? instance, Type type, ChainSegment segment, BindingFlags bindingFlags, out object? value)
    {
        RuntimeMethodCache? cache = BuilderRegistry.Methods(type);
        if (cache is null || !cache.TryGetMethods(segment.Name, segment.Args.Count, (bindingFlags & BindingFlags.Static) != 0, out List<RuntimeMethod>? methods))
        {
            value = null;
            return false;
        }

        foreach (RuntimeMethod candidate in methods!)
        {
            MethodInfo method = candidate.Method;
            ParameterInfo[] parameters = candidate.Parameters;

            var args = new object?[parameters.Length];
            var supported = true;

            for (var i = 0; i < parameters.Length; i++)
            {
                if (TryConvertRuntimeArgument(segment.Args[i], parameters[i].ParameterType, out object? converted))
                {
                    args[i] = converted;
                    continue;
                }

                supported = false;
                break;
            }

            if (!supported)
                continue;

            try
            {
                value = method.Invoke(instance, args);
                return value is not null;
            }
            catch
            {
            }
        }

        value = null;
        return false;
    }

    private static PropertyInfo? GetNearestProperty(Type type, string name, BindingFlags bindingFlags)
    {
        bool isStatic = (bindingFlags & BindingFlags.Static) != 0;

        for (Type? currentType = BuilderRegistry.Methods(type)?.Type; currentType is not null; currentType = currentType.BaseType)
        {
            PropertyInfo? property = isStatic
                ? currentType.GetProperty(name, BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Static)
                : currentType.GetProperty(name, BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Instance);

            if (property is not null)
                return property;
        }

        return null;
    }

    private static bool TryConvertRuntimeArgument(string arg, Type parameterType, out object? value)
    {
        value = null;
        Type targetType = Nullable.GetUnderlyingType(parameterType) ?? parameterType;

        if (targetType == typeof(string))
        {
            value = ParseQuotedTokenLiteral(arg);
            return value is not null;
        }

        if (targetType == typeof(int) && int.TryParse(arg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int number))
        {
            value = number;
            return true;
        }

        if (TryResolveStaticMemberExpression(arg, targetType, out object? resolved))
        {
            value = resolved;
            return true;
        }

        return false;
    }

    private static bool TryResolveStaticMemberExpression(string expression, Type targetType, out object? value)
    {
        value = null;
        ReadOnlySpan<char> text = expression.AsSpan().Trim();
        if (text.IsEmpty)
            return false;

        // Each nonempty segment after the first needs both a separator and a character.
        int capacity = text.Length / 2 + 1;
        Span<Range> parts = capacity <= 64 ? stackalloc Range[capacity] : new Range[capacity];
        int count = text.Split(parts, '.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (count == 0)
            return false;

        int root = 0;
        if (count > 1 && text[parts[0]] is "Quark")
            root = 1;
        else if (count > 2 && text[parts[0]] is "Soenneker" && text[parts[1]] is "Quark")
            root = 2;

        Type? type = BuilderRegistry.Find(text[parts[root]], targetType.Assembly);

        if (type is null)
            return false;

        object? current = null;
        Type currentType = type;

        for (int i = root + 1; i < count; i++)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;

            RuntimeMethodCache? cache = BuilderRegistry.Methods(currentType);
            if (cache is null)
                return false;

            string member = text[parts[i]].ToString();
            PropertyInfo? property = cache.Type.GetProperty(member, flags);

            if (property?.GetMethod is not null)
            {
                current = property.GetValue(null);

                if (current is null)
                    return false;

                currentType = current.GetType();
                continue;
            }

            FieldInfo? field = cache.Type.GetField(member, flags);

            if (field is not null)
            {
                current = field.GetValue(null);

                if (current is null)
                    return false;

                currentType = current.GetType();
                continue;
            }

            return false;
        }

        if (current is null)
            return false;

        if (!targetType.IsAssignableFrom(current.GetType()))
            return false;

        value = current;
        return true;
    }

    private static void SplitClassList(string classList, List<string> result)
    {
        ReadOnlySpan<char> span = classList;
        var ignored = IgnoredRuntimeClassTokens.GetAlternateLookup<ReadOnlySpan<char>>();
        var i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
            int start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i])) i++;
            if (i > start && !ignored.Contains(span[start..i]))
                result.Add(classList.Substring(start, i - start));
        }
    }

    private static IEnumerable<(string Root, List<ChainSegment> Segments, int Start)> EnumerateFluentChains(string text, Dictionary<string, Type>? runtimeRoots = null)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!IsIdentifierStart(text[i]))
                continue;

            int rootStart = i;
            int rootEnd = ReadIdentifier(text, i);
            int cursor = SkipWhitespace(text, rootEnd);

            if (cursor >= text.Length || text[cursor] != '.')
            {
                i = rootEnd - 1;
                continue;
            }

            ReadOnlySpan<char> root = text.AsSpan(rootStart, rootEnd - rootStart);
            string? rootName = null;
            if (runtimeRoots is null)
                rootName = root.ToString();
            else if (root.SequenceEqual("Quark"))
                rootName = "Quark";
            else if (root.SequenceEqual("Soenneker"))
                rootName = "Soenneker";
            else if (runtimeRoots.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(root, out string? key, out _))
                rootName = root.SequenceEqual(key) ? key : root.ToString();

            bool capture = rootName is not null;
            List<ChainSegment>? segments = null;
            int end = cursor;

            while (cursor < text.Length && text[cursor] == '.')
            {
                cursor++;
                cursor = SkipWhitespace(text, cursor);

                if (cursor >= text.Length || !IsIdentifierStart(text[cursor]))
                    break;

                int nameStart = cursor;
                int nameEnd = ReadIdentifier(text, cursor);
                cursor = SkipWhitespace(text, nameEnd);
                List<string> args;

                if (cursor < text.Length && text[cursor] == '(')
                {
                    if (!TryReadParenthesized(text, cursor, out int closeIndex))
                        break;

                    args = capture ? SplitArguments(text.AsSpan(cursor + 1, closeIndex - cursor - 1)) : _emptyArguments;
                    cursor = closeIndex + 1;
                }
                else
                {
                    args = _emptyArguments;
                }

                if (capture)
                    (segments ??= new List<ChainSegment>(4)).Add(new ChainSegment(text.Substring(nameStart, nameEnd - nameStart), args));
                end = cursor;
                if (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                    cursor = SkipWhitespace(text, cursor);
            }

            if (segments is not null)
                yield return (rootName!, segments, rootStart);

            i = Math.Max(i, end - 1);
        }
    }

    private static bool TryReadParenthesized(string text, int openParenIndex, out int closeIndex)
    {
        closeIndex = -1;

        var depth = 1;
        var inString = false;

        for (int i = openParenIndex + 1; i < text.Length; i++)
        {
            char c = text[i];

            if (c == '"' && (i == 0 || text[i - 1] != '\\'))
                inString = !inString;

            if (inString)
                continue;

            if (c == '(')
            {
                depth++;
                continue;
            }

            if (c != ')')
                continue;

            depth--;

            if (depth != 0)
                continue;

            closeIndex = i;
            return true;
        }

        return false;
    }

    private static bool IsIdentifierStart(char c)
    {
        return char.IsLetter(c) || c == '_';
    }

    private static int ReadIdentifier(string text, int index)
    {
        // The caller already verified the initial character.
        int i = index + 1;

        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
            i++;

        return i;
    }

    private static int SkipWhitespace(string text, int index)
    {
        int i = index;

        while (i < text.Length && char.IsWhiteSpace(text[i]))
            i++;

        return i;
    }

    private void LogClasses(string tag, string file, HashSet<string> classNames, int added, string? prefix = null, bool? responsive = null,
        string? className = null)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
            return;

        var classList = new List<string>(classNames);
        classList.Sort(StringComparer.Ordinal);

        if (prefix is not null && responsive is not null && className is not null)
        {
            _logger.LogInformation("{Tag} {File} -> class {ClassName}, prefix={Prefix}, responsive={Responsive}, classes=[{Classes}], lines added={Added}",
                tag, file, className, prefix, responsive.Value, string.Join(", ", classList), added);
            return;
        }

        _logger.LogInformation("{Tag} {File} -> classes=[{Classes}], lines added={Added}", tag, file, string.Join(", ", classList), added);
    }

    private static int AddManifestClasses(HashSet<string> uniqueLines, HashSet<string> classes, bool responsive)
    {
        var added = 0;

        if (responsive)
        {
            foreach (string breakpoint in _responsivePrefixes)
            {
                foreach (string classValue in classes)
                {
                    if (uniqueLines.Add(breakpoint + classValue))
                        added++;
                }
            }

            return added;
        }

        foreach (string classValue in classes)
        {
            if (uniqueLines.Add(classValue))
                added++;
        }

        return added;
    }

    private static bool IsExcluded(string fullPath)
    {
        return ContainsPathSegment(fullPath, "/bin/", @"\bin\") || ContainsPathSegment(fullPath, "/obj/", @"\obj\") || ContainsPathSegment(fullPath, "/node_modules/", @"\node_modules\") ||
               ContainsPathSegment(fullPath, "/.git/", @"\.git\") || ContainsPathSegment(fullPath, "/tailwind/", @"\tailwind\");
    }

    private static bool ContainsPathSegment(string path, string normalizedSegment, string windowsSegment)
    {
        return path.Contains(normalizedSegment, StringComparison.OrdinalIgnoreCase) ||
               path.Contains(windowsSegment, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeFullPath(string path)
    {
        return Path.GetFullPath(path.Trim()
                                    .Trim('"'));
    }

    private static string StripComments(string value)
    {
        value = CStyleCommentRegex()
            .Replace(value, string.Empty);
        value = CppStyleCommentRegex()
            .Replace(value, string.Empty);
        return value;
    }

    private static string StripRazorComments(string value)
    {
        value = RazorCommentRegex()
            .Replace(value, string.Empty);
        value = HtmlCommentRegex()
            .Replace(value, string.Empty);
        return value;
    }

    private static string? TryGetClassBody(string text, int openBraceIndex)
    {
        var depth = 0;

        for (int i = openBraceIndex; i < text.Length; i++)
        {
            char c = text[i];

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;

                if (depth == 0)
                    return text.Substring(openBraceIndex + 1, i - openBraceIndex - 1);
            }
        }

        return null;
    }

    private static string? ParseToken(string arg, string propName)
    {
        arg = arg.Trim();

        if (arg.Length >= 2 && arg[0] == '"' && arg[^1] == '"')
            return arg.Substring(1, arg.Length - 2);

        if (arg.Length >= 3 && arg[0] == '@' && arg[1] == '"' && arg[^1] == '"')
            return arg.Substring(2, arg.Length - 3)
                      .Replace("\"\"", "\"", StringComparison.Ordinal);

        if (arg.Contains('.', StringComparison.Ordinal))
            return propName.ToLowerInvariantFast();

        return propName.ToLowerInvariantFast();
    }

    private static string? ParseQuotedTokenLiteral(string arg)
    {
        arg = arg.Trim();

        if (arg.Length >= 2 && arg[0] == '"' && arg[^1] == '"')
            return NormalizeLiteralToken(arg.Substring(1, arg.Length - 2)
                                            .Replace("\\\"", "\"", StringComparison.Ordinal)
                                            .Replace("\"\"", "\"", StringComparison.Ordinal));

        if (arg.Length >= 3 && arg[0] == '@' && arg[1] == '"' && arg[^1] == '"')
            return NormalizeLiteralToken(arg.Substring(2, arg.Length - 3)
                                            .Replace("\"\"", "\"", StringComparison.Ordinal)
                                            .Replace("\\\"", "\"", StringComparison.Ordinal));

        return null;
    }

    private static string NormalizeLiteralToken(string value)
    {
        value = value.Trim();

        while (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value.Substring(1, value.Length - 2)
                         .Trim();
        }

        return value;
    }

    private static List<string> SplitArguments(ReadOnlySpan<char> args)
    {
        if (!args.Contains(','))
        {
            ReadOnlySpan<char> single = args.Trim();
            return single.IsEmpty ? _emptyArguments : new List<string>(1) { single.ToString() };
        }

        var results = new List<string>(4);
        var start = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var inString = false;

        for (var i = 0; i < args.Length; i++)
        {
            char c = args[i];

            if (c == '"' && (i == 0 || args[i - 1] != '\\'))
            {
                inString = !inString;
                continue;
            }

            if (inString)
                continue;

            switch (c)
            {
                case '(':
                    parenDepth++;
                    break;
                case ')':
                    parenDepth--;
                    break;
                case '[':
                    bracketDepth++;
                    break;
                case ']':
                    bracketDepth--;
                    break;
                case '{':
                    braceDepth++;
                    break;
                case '}':
                    braceDepth--;
                    break;
                case ',' when parenDepth == 0 && bracketDepth == 0 && braceDepth == 0:
                {
                    if (i > start)
                        results.Add(args[start..i].Trim().ToString());

                    start = i + 1;
                    break;
                }
            }
        }

        ReadOnlySpan<char> last = args[start..].Trim();
        if (!last.IsEmpty)
            results.Add(last.ToString());

        return results;
    }

    private static string BuildPrefixedClass(string prefix, string token)
    {
        if (token.IsNullOrWhiteSpace())
            return token;

        if (prefix.IsNullOrWhiteSpace())
            return token;

        if (token.StartsWith(prefix + "-", StringComparison.Ordinal))
            return token;

        if (prefix.EndsWith('-') || prefix.EndsWith(':'))
            return prefix + token;

        if (string.Equals(prefix, token, StringComparison.Ordinal))
            return prefix;

        return $"{prefix}-{token}";
    }

    private static string? ResolveClassName(string prefix, string methodName, List<string> args, string propName)
    {
        if (args.Count == 0)
            return null;

        if (string.Equals(methodName, "ChainValue", StringComparison.Ordinal))
        {
            string? token = ParseToken(args[0], propName);
            return token.HasContent() ? BuildPrefixedClass(prefix, token) : null;
        }

        if (!string.Equals(methodName, "Chain", StringComparison.Ordinal))
            return null;

        if (args.Count == 1)
        {
            string? token = ParseToken(args[0], propName);
            return token.HasContent() ? BuildPrefixedClass(prefix, token) : null;
        }

        string? utility = ParseToken(args[0], propName);

        if (utility.IsNullOrWhiteSpace())
            return null;

        string? value = ParseToken(args[1], propName);

        if (value.IsNullOrWhiteSpace())
            return BuildPrefixedClass(prefix, utility);

        if (string.Equals(utility, "display", StringComparison.Ordinal))
            return value;

        return BuildPrefixedClass(prefix, $"{utility}-{value}");
    }

    private static void AddClassTokens(ISet<string> target, ReadOnlySpan<char> value)
    {
        ReadOnlySpan<char> span = value.Trim();
        if (span.Length == 0 || span[0] == '@')
            return;

        var i = 0;

        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i]))
                i++;

            int start = i;

            while (i < span.Length && !char.IsWhiteSpace(span[i]))
                i++;

            if (i > start)
                AddClassToken(target, span[start..i]);
        }
    }

    private static bool IsValidTailwindClassToken(ReadOnlySpan<char> token)
    {
        if (token.Length < 2)
            return false;

        if (IsBareArbitraryValue(token))
            return false;

        if (HasInvalidUnbracketedDot(token))
            return false;

        if (HasDisallowedTailwindChars(token))
            return false;

        if (token.Slice(0, 1)
                 .IndexOfAny(_validTailwindFirstChar) < 0)
            return false;

        if (token[0] == '@' && !token.StartsWith("@container", StringComparison.Ordinal))
            return false;

        bool hasLetter = false;
        for (int i = 0; i < token.Length; i++)
        {
            if (char.IsLetter(token[i]))
            {
                hasLetter = true;
                break;
            }
        }

        return hasLetter;
    }

    private static bool IsBareArbitraryValue(ReadOnlySpan<char> token)
    {
        return token.Length >= 2 && token[0] == '[' && token[^1] == ']';
    }

    private static bool HasInvalidUnbracketedDot(ReadOnlySpan<char> token)
    {
        var bracketDepth = 0;

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];

            switch (c)
            {
                case '[':
                    bracketDepth++;
                    break;
                case ']':
                    if (bracketDepth > 0)
                        bracketDepth--;
                    break;
                case '.':
                    if (bracketDepth == 0 && !IsDecimalSeparator(token, i))
                        return true;
                    break;
            }
        }

        return false;
    }

    private static bool IsDecimalSeparator(ReadOnlySpan<char> token, int index)
    {
        return index > 0
               && index < token.Length - 1
               && char.IsDigit(token[index - 1])
               && char.IsDigit(token[index + 1]);
    }

    private static bool HasDisallowedTailwindChars(ReadOnlySpan<char> token)
    {
        var bracketDepth = 0;

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];

            switch (c)
            {
                case '[':
                    bracketDepth++;
                    continue;
                case ']':
                    if (bracketDepth > 0)
                        bracketDepth--;
                    continue;
            }

            if (bracketDepth > 0)
                continue;

            switch (c)
            {
                case '(':
                case ')':
                case '\'':
                case '$':
                case '=':
                case ';':
                case ',':
                case '"':
                case ' ':
                case '\t':
                    return true;
            }
        }

        return false;
    }

    private static void AddClassToken(ISet<string> target, ReadOnlySpan<char> token)
    {
        // Repeated utility classes should not allocate strings that the set immediately discards.
        if (target is HashSet<string> set && set.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup))
            lookup.Add(token);
        else
            target.Add(token.ToString());
    }

    private static void AddCandidateClassString(ISet<string> target, ReadOnlySpan<char> value)
    {
        ReadOnlySpan<char> span = value.Trim();
        if (span.Length == 0 || span[0] == '@')
            return;

        var i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i]))
                i++;
            int start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i]))
                i++;
            if (i <= start)
                continue;

            ReadOnlySpan<char> token = span[start..i];
            if (IsValidTailwindClassToken(token))
                AddClassToken(target, token);
        }
    }

    private static void AddGeneralClassStrings(ISet<string> target, string text)
    {
        foreach (ValueMatch match in VerbatimStringLiteralRegex().EnumerateMatches(text))
        {
            ReadOnlySpan<char> value = text.AsSpan(match.Index + 2, match.Length - 3);
            AddLiteralTokens(target, value, "\"\"");
        }

        foreach (ValueMatch match in RegularStringLiteralRegex().EnumerateMatches(text))
        {
            ReadOnlySpan<char> value = text.AsSpan(match.Index + 1, match.Length - 2);
            AddLiteralTokens(target, value, "\\\"");
        }
    }

    private static void AddLiteralTokens(ISet<string> target, ReadOnlySpan<char> value, string escapedQuote)
    {
        int index = value.IndexOf(escapedQuote, StringComparison.Ordinal);
        if (index < 0)
        {
            AddCandidateClassString(target, value);
            return;
        }

        using var decoded = new PooledStringBuilder(stackalloc char[128]);
        do
        {
            decoded.Append(value[..index]);
            decoded.Append('"');
            value = value[(index + escapedQuote.Length)..];
            index = value.IndexOf(escapedQuote, StringComparison.Ordinal);
        } while (index >= 0);

        decoded.Append(value);
        AddCandidateClassString(target, decoded.AsSpan());
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(Math.Max(4, args.Length / 2), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length - 1; i++)
        {
            string arg = args[i];

            if (arg.Length > 2 && arg[0] == '-' && arg[1] == '-')
            {
                map[arg] = args[i + 1];
                i++;
            }
        }

        return map;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
