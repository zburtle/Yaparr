using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Yaparr.Chat;

namespace Yaparr.Tests;

/// <summary>Keeps the labels in <see cref="TestTraits"/> on the classes that need them, including classes written later.</summary>
public class TestTraitsTests
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly Assembly Tests = typeof(TestTraitsTests).Assembly;

    private static IEnumerable<Type> TestClasses() => Tests.GetTypes().Where(t => !t.IsAbstract &&
        t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public).Any(m => m.IsDefined(typeof(FactAttribute), inherit: true)));

    private static bool HasTrait(Type type, string name, string value)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (t.GetCustomAttributesData().Any(a => a.AttributeType == typeof(TraitAttribute)
                    && (string?)a.ConstructorArguments[0].Value == name && (string?)a.ConstructorArguments[1].Value == value))
                return true;
        return false;
    }

    private static string? CollectionOf(Type type)
    {
        for (var t = type; t != null; t = t.BaseType)
            if (t.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType == typeof(CollectionAttribute)) is { } a)
                return (string?)a.ConstructorArguments[0].Value;
        return null;
    }

    [Fact]
    public void Classes_that_run_by_themselves_and_no_others_are_labelled_Run_Alone()
    {
        var alone = Tests.GetTypes()
            .SelectMany(t => t.GetCustomAttributesData())
            .Where(a => a.AttributeType == typeof(CollectionDefinitionAttribute)
                && a.NamedArguments.Any(n => n.MemberName == nameof(CollectionDefinitionAttribute.DisableParallelization) && n.TypedValue.Value is true))
            .Select(a => (string)a.ConstructorArguments[0].Value!)
            .ToHashSet();
        Assert.NotEmpty(alone);

        var wrong = TestClasses()
            .Where(t => (CollectionOf(t) is { } c && alone.Contains(c)) != HasTrait(t, TestTraits.Run, TestTraits.Alone))
            .Select(t => t.FullName)
            .Order()
            .ToList();

        Assert.True(wrong.Count == 0, "[Trait(TestTraits.Run, TestTraits.Alone)] goes on exactly the classes in a collection with DisableParallelization. Wrong on:\n" + string.Join("\n", wrong));
    }

    // Product types that open a socket or start a tunnel when made, and the framework's own.
    private static readonly HashSet<Type> OutsideWorld =
    [
        typeof(ChatNode),
        typeof(Yaparr.Transport.PeerNetwork),
        typeof(Yaparr.Transport.UdpMux),
        typeof(Yaparr.Transport.PortMapper),
        typeof(Yaparr.Discovery.LocalServiceDiscovery),
        typeof(Yaparr.Vpn.WireGuardTunnel),
        typeof(System.Net.Sockets.Socket),
        typeof(System.Net.Sockets.UdpClient),
        typeof(System.Net.Sockets.TcpClient),
        typeof(System.Net.Sockets.TcpListener),
        typeof(System.Net.HttpListener),
        typeof(System.Diagnostics.Process),
    ];

    [Fact]
    public void Classes_that_start_a_node_a_socket_or_a_process_are_labelled_Category_Integration()
    {
        var missing = TestClasses()
            .Where(t => !HasTrait(t, TestTraits.Category, TestTraits.Integration) && ReachesOutsideWorld(t))
            .Select(t => t.FullName)
            .Order()
            .ToList();

        Assert.True(missing.Count == 0, "Add [Trait(TestTraits.Category, TestTraits.Integration)] to:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void The_search_follows_helpers_and_async_methods()
    {
        // LargeRoomTests only makes its nodes through MediaTreeTests.Cluster and TestUtil; BencodeTests makes nothing of the kind.
        Assert.True(ReachesOutsideWorld(typeof(LargeRoomTests)));
        Assert.False(ReachesOutsideWorld(typeof(BencodeTests)));
    }

    /// <summary>
    /// Whether the class's code, or any code in this assembly that it calls, makes one of <see cref="OutsideWorld"/> or calls Process.Start.
    /// It reads the compiled instructions, so it does not see what product code does further down: such a class is labelled by hand.
    /// </summary>
    private static bool ReachesOutsideWorld(Type testClass)
    {
        var queue = new Queue<MethodBase>();
        var seen = new HashSet<MethodBase>();

        void Add(MethodBase method)
        {
            if (!seen.Add(method)) return;
            queue.Enqueue(method);
            // In a Release build the instructions of an async or iterator method are in a type the caller never names.
            if (method.GetCustomAttribute<StateMachineAttribute>() is { } machine && machine.StateMachineType.GetMethod("MoveNext", All) is { } next)
                Add(next);
        }

        void AddAll(Type type)
        {
            foreach (var m in type.GetMethods(All)) Add(m);
            foreach (var c in type.GetConstructors(All)) Add(c);
        }

        AddAll(testClass);

        while (queue.TryDequeue(out var method))
        {
            foreach (var (code, member) in References(method))
            {
                if (member is MethodBase called)
                {
                    var owner = called.DeclaringType;
                    if (owner != null && code == OpCodes.Newobj && OutsideWorld.Contains(owner)) return true;
                    if (owner == typeof(System.Diagnostics.Process) && called.Name == "Start") return true;
                    if (owner?.Assembly != Tests) continue;
                    Add(called);
                    // A fake made here is called back through its interfaces, which no instruction here names.
                    if (code == OpCodes.Newobj) AddAll(owner);
                }
            }
        }
        return false;
    }

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(c => c.Value);

    private static IEnumerable<(OpCode Code, MemberInfo Member)> References(MethodBase method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        if (il == null) yield break;
        var typeArguments = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var methodArguments = method is MethodInfo { IsGenericMethod: true } m ? m.GetGenericArguments() : null;

        for (int at = 0; at < il.Length;)
        {
            short value = il[at++];
            if (value == 0xFE) value = unchecked((short)(0xFE00 | il[at++]));
            var code = Codes[value];
            if (code.OperandType == OperandType.InlineMethod)
                yield return (code, method.Module.ResolveMember(BitConverter.ToInt32(il, at), typeArguments, methodArguments)!);
            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                _ => 4,
            };
        }
    }
}
