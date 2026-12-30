using PostHog.Library;
using PostHog.Versioning;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PostHog.ErrorTracking;

/// <summary>
/// Provides methods to build properties for exception events.
/// </summary>
internal class ExceptionPropertiesBuilder
{
    private const int DEFAULT_MAX_LENGTH = 1024;
    private const int DEFAULT_MAX_LINES = 5;
    private const int DEFAULT_MAX_EXCEPTION_DEPTH = 4;
    private const int DEFAULT_MAX_STACK_FRAMES = 50;
    private const int DEFAULT_MAX_EXCEPTIONS = 50;

    public static Dictionary<string, object> Build(
        Dictionary<string, object> properties,
        Exception exception,
        ExceptionCaptureBoundary? boundary = null)
    {
        properties["$exception_type"] = exception.GetType().FullName ?? exception.GetType().Name;
        properties["$exception_message"] = exception.Message;
        properties["$exception_level"] = boundary?.Level ?? "error";
        // $exception_source is SDK-owned: only a capture boundary may set it, never the caller's property bag.
        if (boundary is not null)
        {
            properties["$exception_source"] = boundary.Source;
        }
        else
        {
            properties.Remove("$exception_source");
        }
        properties["$lib"] = "posthog-dotnet";
        properties["$lib_version"] = VersionConstants.Version;
        properties["$os"] = OperatingSystemInfo.Name;
        properties["$os_version"] = OperatingSystemInfo.Version;
        properties["$net_runtime"] = RuntimeInformation.FrameworkDescription;

        properties["$exception_list"] = BuildExceptionList(exception, boundary);
        TryAddTraceContext(properties);

        return properties;
    }

    private static void TryAddTraceContext(Dictionary<string, object> properties)
    {
        try
        {
            var activity = Activity.Current;
            if (activity is null || activity.IdFormat != ActivityIdFormat.W3C
                || activity.TraceId == default || activity.SpanId == default)
            {
                return;
            }

            var traceId = activity.TraceId.ToHexString();
            var spanId = activity.SpanId.ToHexString();
            if (!properties.ContainsKey("$trace_id"))
            {
                properties["$trace_id"] = traceId;
            }
            if (!properties.ContainsKey("$span_id"))
            {
                properties["$span_id"] = spanId;
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static List<Dictionary<string, object>> BuildExceptionList(
        Exception exception, ExceptionCaptureBoundary? boundary)
    {
        var list = new List<Dictionary<string, object>>();
        var seen = new HashSet<Exception>();

        var stack = new Stack<(Exception ex, int depth, (int id, string relationship)? parent)>();
        stack.Push((exception, 0, null));

        while (stack.Count > 0 && seen.Count <= DEFAULT_MAX_EXCEPTIONS)
        {
            var (ex, depth, parent) = stack.Pop();
            if (!seen.Add(ex)) continue;

            var exceptionId = list.Count;

            // The outermost entry carries the capture boundary. Nested entries are only known to be chained:
            // their handled state is not independently known, so it is omitted rather than derived.
            var mechanism = parent is not { } link
                ? new Dictionary<string, object>
                {
                    ["type"] = boundary?.MechanismType ?? "generic",
                    ["handled"] = boundary?.Handled ?? true,
                    ["synthetic"] = false,
                    ["exception_id"] = exceptionId
                }
                : new Dictionary<string, object>
                {
                    ["type"] = "chained",
                    ["source"] = link.relationship,
                    ["synthetic"] = false,
                    ["exception_id"] = exceptionId,
                    ["parent_id"] = link.id
                };

            list.Add(new Dictionary<string, object>
            {
                ["type"] = ex.GetType().FullName ?? ex.GetType().Name,
                ["value"] = ex.Message,
                ["mechanism"] = mechanism,
                ["stacktrace"] = new Dictionary<string, object>
                {
                    ["frames"] = BuildStackFrameList(ex),
                    ["type"] = "raw"
                }
            });

            if (depth >= DEFAULT_MAX_EXCEPTION_DEPTH)
            {
                continue;
            }

            if (ex is AggregateException aex)
            {
                foreach (var inner in aex.Flatten().InnerExceptions.Reverse())
                {
                    if (inner is not null)
                    {
                        stack.Push((inner, depth + 1, (exceptionId, "member")));
                    }
                }
            }
            else if (ex.InnerException is not null)
            {
                stack.Push((ex.InnerException, depth + 1, (exceptionId, "cause")));
            }
        }

        return list;
    }

    private static List<Dictionary<string, object>> BuildStackFrameList(Exception exception)
    {
        var stackFrames = new List<Dictionary<string, object>>();
        var stackTrace = new System.Diagnostics.StackTrace(exception, true);

        foreach (var frame in stackTrace.GetFrames() ?? [])
        {
            if (stackFrames.Count >= DEFAULT_MAX_STACK_FRAMES)
            {
                break;
            }

            var method = frame.GetMethod();
            if (IsStackTraceHidden(method))
            {
                continue;
            }

            var displayMethod = GetDisplayMethod(method);
            if (displayMethod != method && IsStackTraceHidden(displayMethod))
            {
                continue;
            }

            var fileName = frame.GetFileName();
            var lineNumber = frame.GetFileLineNumber();
            var columnNumber = frame.GetFileColumnNumber();

            var frameDetails = new Dictionary<string, object>
            {
                ["platform"] = "custom",
                ["lang"] = "dotnet",
                ["filename"] = Path.GetFileName(fileName) ?? "",
                ["abs_path"] = fileName ?? "",
                ["function"] = displayMethod?.Name ?? "",
                ["module"] = displayMethod?.DeclaringType?.FullName ?? "",
                ["lineno"] = lineNumber,
                ["colno"] = columnNumber
            };

            if (string.IsNullOrEmpty(fileName))
            {
                stackFrames.Add(frameDetails);
                continue;
            }

            var sourceContext = BuildSourceCodeContext(fileName!, lineNumber, columnNumber,
                DEFAULT_MAX_LINES, DEFAULT_MAX_LENGTH);

            frameDetails["pre_context"] = sourceContext.PreContext ?? [];
            frameDetails["context_line"] = sourceContext.ContextLine ?? "";
            frameDetails["post_context"] = sourceContext.PostContext ?? [];

            stackFrames.Add(frameDetails);
        }

        // .NET lists the crash site first; PostHog expects the oldest call first and the crash site last.
        // Reversing after the loop keeps the frames nearest the crash site when the cap is hit.
        stackFrames.Reverse();

        return stackFrames;
    }

    private static MethodBase? GetDisplayMethod(MethodBase? method)
    {
        if (method?.Name != nameof(IAsyncStateMachine.MoveNext))
        {
            return method;
        }

        var stateMachineType = method?.DeclaringType;
        if (stateMachineType is null ||
            !stateMachineType.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
        {
            return method;
        }

        var isAsyncStateMachine = typeof(IAsyncStateMachine).IsAssignableFrom(stateMachineType);
        var declaringType = stateMachineType.DeclaringType;
        if (declaringType is null)
        {
            return method;
        }

        foreach (var sourceMethod in declaringType.GetMethods(
                     BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
                     BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            var asyncStateMachine = sourceMethod.GetCustomAttribute<AsyncStateMachineAttribute>();
            if (isAsyncStateMachine && IsStateMachineType(asyncStateMachine?.StateMachineType, stateMachineType))
            {
                return sourceMethod;
            }

            if (HasAsyncIteratorStateMachineAttribute(sourceMethod, stateMachineType))
            {
                return sourceMethod;
            }

            var iteratorStateMachine = sourceMethod.GetCustomAttribute<IteratorStateMachineAttribute>();
            if (IsStateMachineType(iteratorStateMachine?.StateMachineType, stateMachineType))
            {
                return sourceMethod;
            }
        }

        return method;
    }

    private static bool HasAsyncIteratorStateMachineAttribute(MethodInfo sourceMethod, Type stateMachineType)
    {
        foreach (var attribute in sourceMethod.GetCustomAttributesData())
        {
            if (attribute.AttributeType.FullName == "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute" &&
                attribute.ConstructorArguments.FirstOrDefault().Value is Type attributedType &&
                IsStateMachineType(attributedType, stateMachineType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsStateMachineType(Type? attributedType, Type stateMachineType)
        => attributedType == stateMachineType ||
           (attributedType?.IsGenericType == true && stateMachineType.IsGenericType &&
            attributedType.GetGenericTypeDefinition() == stateMachineType.GetGenericTypeDefinition());

    private static bool IsStackTraceHidden(MethodBase? method)
        => method is not null &&
           (HasStackTraceHiddenAttribute(method) || HasStackTraceHiddenAttribute(method.DeclaringType));

    private static bool HasStackTraceHiddenAttribute(MemberInfo? member)
    {
        try
        {
            return member?.GetCustomAttributesData().Any(attribute =>
                attribute.AttributeType.FullName == "System.Diagnostics.StackTraceHiddenAttribute") == true;
        }
        // Some runtime-generated members, such as reflection invoke stubs, don't implement attribute reads.
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException)
        {
            return false;
        }
    }

    private static SourceCodeContext BuildSourceCodeContext(
        string absolutePath,
        int lineNumber,
        int columnNumber,
        int maxLines = 0,
        int maxLength = 0)
    {
        string[]? pre = null;
        string? line = null;
        string[]? post = null;

        try
        {
            var lines = ReadAllLinesSafely(absolutePath);

            if (lines == null)
            {
                return new SourceCodeContext(pre, line, post);
            }

            var lineIndex = lineNumber - 1;

            int start = Math.Max(0, lineIndex - maxLines);
            int end = Math.Min(lines.Length - 1, lineIndex + maxLines);
            var truncatedLines = lines.Select(l => l.Trim('\r', '\n')
                .TruncateByBytes(maxLength)
                .TruncateByCharacters(maxLength))
                .ToArray();

            pre = truncatedLines.Skip(start).Take(Math.Max(0, lineIndex - start)).ToArray();
            line = (lineIndex >= 0 && lineNumber <= lines.Length) ? truncatedLines[lineIndex] : "";
            post = truncatedLines.Skip(lineNumber).Take(Math.Max(0, end - lineNumber + 1)).ToArray();

            return new SourceCodeContext(pre, line, post);
        }
        catch (Exception ex) when (ex is
            ArgumentNullException or
            ArgumentOutOfRangeException or
            ArgumentException or
            OverflowException or
            EncoderFallbackException or
            DecoderFallbackException)
        {
            return new SourceCodeContext(pre, line, post);
        }
    }

    private static string[]? ReadAllLinesSafely(string absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath) || !File.Exists(absolutePath))
            return null;

        try
        {
            return File.ReadAllLines(absolutePath);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
