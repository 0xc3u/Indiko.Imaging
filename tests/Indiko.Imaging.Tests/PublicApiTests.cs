using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Indiko.Imaging.Tests;

/// <summary>
/// Holds the public API to the reviewed list in <c>PublicApi.txt</c>, so that no change to it is
/// accidental: anything added, removed or altered fails here until the list is updated in the
/// same change. On a mismatch the current surface is written beside the list as
/// <c>PublicApi.received.txt</c>; compare the two, and copy it over the list if the change is meant.
/// </summary>
public sealed class PublicApiTests
{
    [Fact]
    public void ThePublicApiIsTheReviewedOne()
    {
        // A CI build maps source paths (/_/...), so the list is also copied beside the tests.
        var folder = Path.GetDirectoryName(SourcePath())!;
        if (!File.Exists(Path.Combine(folder, "PublicApi.txt")))
        {
            folder = AppContext.BaseDirectory;
        }

        var approvedPath = Path.Combine(folder, "PublicApi.txt");
        var receivedPath = Path.Combine(folder, "PublicApi.received.txt");
        var current = Describe(typeof(Image).Assembly);
        var approved = File.Exists(approvedPath) ? File.ReadAllText(approvedPath).ReplaceLineEndings("\n") : "";
        if (current == approved)
        {
            File.Delete(receivedPath);
            return;
        }

        File.WriteAllText(receivedPath, current);
        var added = current.Split('\n').Except(approved.Split('\n')).Take(20);
        var removed = approved.Split('\n').Except(current.Split('\n')).Take(20);
        Assert.Fail($"""
            The public API changed. Review {receivedPath} and, if the change is meant, copy it over PublicApi.txt.
            Added (first 20):
              {string.Join("\n  ", added)}
            Removed (first 20):
              {string.Join("\n  ", removed)}
            """);
    }

    private static string SourcePath([CallerFilePath] string path = "") => path;

    /// <summary>One line per public type and member, sorted, in a C#-like notation.</summary>
    internal static string Describe(Assembly assembly)
    {
        var lines = new List<string>();
        foreach (var type in assembly.GetExportedTypes().Where(t => !Unspeakable(t.Name)))
        {
            var name = TypeName(type);
            lines.Add($"{name} : {Kind(type)}{Bases(type)}");
            if (type.IsEnum)
            {
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    lines.Add($"{name} :: {field.Name} = {Convert.ToInt64(field.GetRawConstantValue(), System.Globalization.CultureInfo.InvariantCulture)}");
                }

                continue;
            }

            if (typeof(Delegate).IsAssignableFrom(type))
            {
                var invoke = type.GetMethod("Invoke")!;
                lines.Add($"{name} :: {TypeName(invoke.ReturnType)} Invoke({Parameters(invoke)})");
                continue;
            }

            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var member in type.GetMembers(Flags))
            {
                if (Unspeakable(member.Name) || member is Type || Describe(member) is not { } text)
                {
                    continue;
                }

                lines.Add($"{name} :: {text}");
            }
        }

        lines.Sort(StringComparer.Ordinal);
        return string.Join("\n", lines) + "\n";
    }

    private static string? Describe(MemberInfo member)
    {
        switch (member)
        {
            case ConstructorInfo c when Visible(c):
                return $"{(c.IsStatic ? "static " : "")}.ctor({Parameters(c)})";
            case MethodInfo m when Visible(m) && !m.IsSpecialName:
                return $"{Modifiers(m)}{TypeName(m.ReturnType)} {m.Name}{GenericArguments(m)}({Parameters(m)})";
            case MethodInfo m when Visible(m) && m.Name.StartsWith("op_", StringComparison.Ordinal):
                return $"static {TypeName(m.ReturnType)} {m.Name}({Parameters(m)})";
            case PropertyInfo p:
            {
                var get = p.GetMethod is { } g && Visible(g) ? g : null;
                var set = p.SetMethod is { } s && Visible(s) ? s : null;
                if (get is null && set is null)
                {
                    return null;
                }

                var init = set is not null && set.ReturnParameter.GetRequiredCustomModifiers().Any(t => t.Name == "IsExternalInit");
                var accessors = (get is null ? "" : " get;") + (set is null ? "" : init ? " init;" : " set;");
                var index = p.GetIndexParameters() is { Length: > 0 } ip ? $"[{string.Join(", ", ip.Select(x => $"{TypeName(x.ParameterType)} {x.Name}"))}]" : "";
                return $"{Modifiers((get ?? set)!)}{TypeName(p.PropertyType)} {p.Name}{index} {{{accessors} }}";
            }

            case FieldInfo f when f.IsPublic || f.IsFamily || f.IsFamilyOrAssembly:
                return f.IsLiteral
                    ? $"const {TypeName(f.FieldType)} {f.Name} = {Literal(f.GetRawConstantValue())}"
                    : $"{(f.IsStatic ? "static " : "")}{(f.IsInitOnly ? "readonly " : "")}{TypeName(f.FieldType)} {f.Name}";
            case EventInfo e when e.AddMethod is { } add && Visible(add):
                return $"event {TypeName(e.EventHandlerType!)} {e.Name}";
            default:
                return null;
        }
    }

    private static bool Visible(MethodBase m) => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly;

    private static bool Unspeakable(string name) => name.Contains('<', StringComparison.Ordinal) || name.Contains('$', StringComparison.Ordinal);

    private static string Modifiers(MethodInfo m)
    {
        var text = new StringBuilder();
        text.Append(m.IsFamily || m.IsFamilyOrAssembly ? "protected " : "");
        text.Append(m.IsStatic ? "static " : "");
        if (m.IsAbstract && !m.DeclaringType!.IsInterface)
        {
            text.Append("abstract ");
        }
        else if (m.IsVirtual && !m.IsFinal && !m.DeclaringType!.IsInterface)
        {
            text.Append(m.GetBaseDefinition() == m ? "virtual " : "override ");
        }
        else if (m.IsVirtual && m.GetBaseDefinition() != m)
        {
            text.Append("override ");
        }

        return text.ToString();
    }

    private static string Kind(Type t) =>
        t.IsEnum ? "enum"
        : t.IsInterface ? "interface"
        : typeof(Delegate).IsAssignableFrom(t) ? "delegate"
        : t.IsValueType ? (t.IsDefined(typeof(IsReadOnlyAttribute)) ? "readonly struct" : "struct")
        : t.IsAbstract && t.IsSealed ? "static class"
        : t.IsAbstract ? "abstract class"
        : t.IsSealed ? "sealed class"
        : "class";

    private static string Bases(Type t)
    {
        var bases = new List<string>();
        if (t.BaseType is { } b && b != typeof(object) && b != typeof(ValueType) && b != typeof(Enum) && !typeof(Delegate).IsAssignableFrom(t))
        {
            bases.Add(TypeName(b));
        }

        var inherited = t.BaseType?.GetInterfaces() ?? [];
        bases.AddRange(t.GetInterfaces().Where(i => !inherited.Contains(i)).Select(TypeName).Order(StringComparer.Ordinal));
        return bases.Count == 0 ? "" : " (" + string.Join(", ", bases) + ")";
    }

    private static string GenericArguments(MethodInfo m) =>
        m.IsGenericMethodDefinition ? $"<{string.Join(", ", m.GetGenericArguments().Select(a => a.Name))}>" : "";

    private static string Parameters(MethodBase m) => string.Join(", ", m.GetParameters().Select(p =>
    {
        var type = p.ParameterType;
        var prefix = type.IsByRef ? (p.IsOut ? "out " : p.IsIn ? "in " : "ref ") : "";
        if (p.IsDefined(typeof(ParamArrayAttribute)) || p.GetCustomAttributes().Any(a => a.GetType().Name == "ParamCollectionAttribute"))
        {
            prefix = "params " + prefix;
        }

        if (m.IsStatic && m.IsDefined(typeof(ExtensionAttribute)) && p.Position == 0)
        {
            prefix = "this " + prefix;
        }

        var text = $"{prefix}{TypeName(type.IsByRef ? type.GetElementType()! : type)} {p.Name}";
        return p.HasDefaultValue ? $"{text} = {Literal(p.RawDefaultValue)}" : text;
    }));

    private static string Literal(object? value) => value switch
    {
        null => "null",
        string s => $"\"{s}\"",
        bool b => b ? "true" : "false",
        float f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f",
        double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static readonly Dictionary<Type, string> Keywords = new()
    {
        [typeof(void)] = "void", [typeof(bool)] = "bool", [typeof(byte)] = "byte", [typeof(sbyte)] = "sbyte",
        [typeof(short)] = "short", [typeof(ushort)] = "ushort", [typeof(int)] = "int", [typeof(uint)] = "uint",
        [typeof(long)] = "long", [typeof(ulong)] = "ulong", [typeof(float)] = "float", [typeof(double)] = "double",
        [typeof(decimal)] = "decimal", [typeof(char)] = "char", [typeof(string)] = "string", [typeof(object)] = "object",
        [typeof(nint)] = "nint", [typeof(nuint)] = "nuint",
    };

    private static string TypeName(Type t)
    {
        if (Keywords.TryGetValue(t, out var keyword))
        {
            return keyword;
        }

        if (t.IsGenericParameter)
        {
            return t.Name;
        }

        if (t.IsArray)
        {
            return $"{TypeName(t.GetElementType()!)}[{new string(',', t.GetArrayRank() - 1)}]";
        }

        if (t.IsPointer)
        {
            return TypeName(t.GetElementType()!) + "*";
        }

        if (Nullable.GetUnderlyingType(t) is { } underlying)
        {
            return TypeName(underlying) + "?";
        }

        var name = t.IsNested ? $"{TypeName(t.DeclaringType!)}.{t.Name}" : $"{t.Namespace}.{t.Name}";
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        if (tick >= 0)
        {
            name = name[..tick];
        }

        if (t.IsGenericType)
        {
            var own = t.GetGenericArguments().Skip(t.IsNested ? t.DeclaringType!.GetGenericArguments().Length : 0);
            name += $"<{string.Join(", ", own.Select(TypeName))}>";
        }

        return name;
    }
}
