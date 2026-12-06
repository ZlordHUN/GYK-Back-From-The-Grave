using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One field the closure of a node's handler must capture: its name and exact type.</summary>
    public readonly struct PresentationHandlerCapturedField
    {
        public readonly string Name;
        public readonly Type FieldType;

        public PresentationHandlerCapturedField(string name, Type fieldType)
        {
            Name = name;
            FieldType = fieldType;
        }
    }

    /// <summary>A game method that must call another, so the scope knows the second is the first's own work.</summary>
    public readonly struct PresentationHandlerNestedCall
    {
        public readonly MethodBase Via;
        public readonly MethodBase Reaches;

        public PresentationHandlerNestedCall(MethodBase via, MethodBase reaches)
        {
            Via = via;
            Reaches = reaches;
        }
    }

    /// <summary>
    /// What one node's handler must look like before the lane arms the handler
    /// scope from it. Most handlers are <c>RegisterPorts</c> closures: the
    /// compiler puts each in a generated nested type of the node, with the
    /// captured ports as its fields. One handler is a named method of the node.
    /// </summary>
    public sealed class PresentationHandlerShape
    {
        public PresentationHandlerShape(
            PresentationScopedNode node,
            Type nodeType,
            Type flowType,
            string namedHandler,
            PresentationHandlerCapturedField[] capturedFields,
            MethodBase[] requiredCalls,
            PresentationHandlerNestedCall[] nestedCalls,
            string watchedInput = null)
        {
            Node = node;
            NodeType = nodeType;
            FlowType = flowType;
            NamedHandler = namedHandler;
            CapturedFields = capturedFields ?? new PresentationHandlerCapturedField[0];
            RequiredCalls = requiredCalls ?? new MethodBase[0];
            NestedCalls = nestedCalls ?? new PresentationHandlerNestedCall[0];
            WatchedInput = watchedInput;
        }

        public PresentationScopedNode Node { get; private set; }

        public Type NodeType { get; private set; }

        /// <summary>The type of the handler's one parameter, the game's <c>Flow</c>.</summary>
        public Type FlowType { get; private set; }

        /// <summary>
        /// The name of a handler that is a method of the node itself; null for
        /// a <c>RegisterPorts</c> closure.
        /// </summary>
        public string NamedHandler { get; private set; }

        /// <summary>The exact instance fields the handler's closure holds; none for a named handler.</summary>
        public PresentationHandlerCapturedField[] CapturedFields { get; private set; }

        /// <summary>The methods the handler's IL must call, so the scope covers the node's own work.</summary>
        public MethodBase[] RequiredCalls { get; private set; }

        /// <summary>
        /// Game methods that must in turn call the native methods the node
        /// reaches through them.
        /// </summary>
        public PresentationHandlerNestedCall[] NestedCalls { get; private set; }

        /// <summary>
        /// The name of the captured field that holds the port whose read
        /// decides what the node does; null for a node that is watched by its
        /// native calls alone. It must be one of the captured fields, of a
        /// closure handler, and the lane arms the scope with the port that field
        /// holds when the handler starts: the port object, never its value.
        /// </summary>
        public string WatchedInput { get; private set; }
    }

    /// <summary>
    /// Finds the handler of a watched node and checks it before a hook arms the
    /// handler scope from it. A handler that does not match is refused with a
    /// reason, so the lane patches the nodes that still look as they did when
    /// the lane was written and leaves the others alone. It reads only
    /// reflection metadata and the handler's IL, so a test can run it on stand-in
    /// types.
    /// </summary>
    public static class PresentationHandlerResolver
    {
        public const string ClosureHandlerPrefix = "<RegisterPorts>b__";

        private const BindingFlags AllMembers =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static readonly OpCode[] OneByteOpCodes = new OpCode[256];
        private static readonly OpCode[] TwoByteOpCodes = new OpCode[256];

        static PresentationHandlerResolver()
        {
            foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.FieldType != typeof(OpCode))
                    continue;

                OpCode opCode = (OpCode)field.GetValue(null);
                ushort value = unchecked((ushort)opCode.Value);
                if (opCode.Size == 1)
                    OneByteOpCodes[value & 0xFF] = opCode;
                else if (opCode.Size == 2)
                    TwoByteOpCodes[value & 0xFF] = opCode;
            }
        }

        /// <summary>
        /// The one handler of the node, when it is exactly the shape: for a
        /// closure, exactly one <c>&lt;RegisterPorts&gt;b__</c> method of a
        /// compiler-generated nested type takes the flow and returns nothing,
        /// and that type holds exactly the expected instance fields; for a
        /// named handler, the node declares that one instance method. Its IL
        /// must then call every required method, and each nested pair must hold.
        /// </summary>
        public static bool TryResolve(PresentationHandlerShape shape, out MethodInfo handler, out string refusal)
        {
            FieldInfo watched;
            return TryResolve(shape, out handler, out watched, out refusal);
        }

        /// <summary>
        /// As above, and for a shape that names a watched input, the field of
        /// the handler's closure that holds its port: the captured field of
        /// that name, which the exact-fields check has already found. A
        /// watched input of a named handler, or one that no captured field
        /// holds, is refused; a shape without one resolves with a null field.
        /// </summary>
        public static bool TryResolve(
            PresentationHandlerShape shape, out MethodInfo handler, out FieldInfo watchedInput, out string refusal)
        {
            handler = null;
            watchedInput = null;
            refusal = null;
            if (shape == null || shape.NodeType == null || shape.FlowType == null ||
                shape.Node == PresentationScopedNode.None)
            {
                refusal = "the node has no shape";
                return false;
            }

            if (shape.WatchedInput != null && (shape.NamedHandler != null || shape.WatchedInput.Length == 0))
            {
                refusal = "a watched input needs a closure handler that captures it";
                return false;
            }

            MethodInfo found = shape.NamedHandler == null
                ? FindClosureHandler(shape, out refusal)
                : FindNamedHandler(shape, out refusal);
            if (found == null)
                return false;

            if (found.IsStatic || found.IsGenericMethod || found.ReturnType != typeof(void))
            {
                refusal = "the handler is static, generic or returns a value";
                return false;
            }

            MethodBase[] called = CalledMethods(found);
            if (called == null)
            {
                refusal = "the handler's IL cannot be read";
                return false;
            }

            if (shape.RequiredCalls.Length == 0)
            {
                refusal = "the node requires no call";
                return false;
            }

            foreach (MethodBase required in shape.RequiredCalls)
            {
                if (required == null)
                {
                    refusal = "a method the handler must call was not found";
                    return false;
                }

                if (!Contains(called, required))
                {
                    refusal = "the handler does not call " + Describe(required);
                    return false;
                }
            }

            foreach (PresentationHandlerNestedCall nested in shape.NestedCalls)
            {
                MethodBase[] inner = nested.Via == null || nested.Reaches == null ? null : CalledMethods(nested.Via);
                if (inner == null || !Contains(inner, nested.Reaches))
                {
                    refusal = "the game method it plays through no longer calls " +
                              (nested.Reaches == null ? "the native method" : Describe(nested.Reaches));
                    return false;
                }
            }

            FieldInfo port = null;
            if (shape.WatchedInput != null)
            {
                port = found.DeclaringType.GetField(
                    shape.WatchedInput, AllMembers | BindingFlags.DeclaredOnly);
                if (port == null || port.IsStatic)
                {
                    refusal = "the handler's closure holds no field " + shape.WatchedInput;
                    return false;
                }
            }

            handler = found;
            watchedInput = port;
            return true;
        }

        /// <summary>
        /// The methods a method's IL calls with <c>call</c>, <c>callvirt</c> or
        /// <c>newobj</c>, in order and with repeats; null when the IL cannot be
        /// read. An operand that does not resolve is skipped.
        /// </summary>
        public static MethodBase[] CalledMethods(MethodBase method)
        {
            byte[] il;
            Module module;
            Type[] typeArguments;
            Type[] methodArguments;
            try
            {
                MethodBody body = method == null ? null : method.GetMethodBody();
                il = body == null ? null : body.GetILAsByteArray();
                module = method == null ? null : method.Module;
                typeArguments = method != null && method.DeclaringType != null && method.DeclaringType.IsGenericType
                    ? method.DeclaringType.GetGenericArguments()
                    : null;
                methodArguments = method != null && method.IsGenericMethod ? method.GetGenericArguments() : null;
            }
            catch (Exception)
            {
                return null;
            }

            if (il == null || module == null)
                return null;

            var calls = new List<MethodBase>();
            int position = 0;
            while (position < il.Length)
            {
                OpCode opCode;
                byte first = il[position++];
                if (first == 0xFE)
                {
                    if (position >= il.Length)
                        return null;
                    opCode = TwoByteOpCodes[il[position++]];
                }
                else
                {
                    opCode = OneByteOpCodes[first];
                }

                if (opCode.Name == null)
                    return null;

                int size = OperandSize(opCode.OperandType, il, position);
                if (size < 0 || position + size > il.Length)
                    return null;

                if (opCode.OperandType == OperandType.InlineMethod &&
                    (opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj))
                {
                    try
                    {
                        MethodBase callee = module.ResolveMethod(
                            BitConverter.ToInt32(il, position), typeArguments, methodArguments);
                        if (callee != null)
                            calls.Add(callee);
                    }
                    catch (Exception)
                    {
                        // An operand this metadata cannot resolve is not one
                        // of the methods the shape names.
                    }
                }

                position += size;
            }

            return calls.ToArray();
        }

        /// <summary>
        /// The same method: one handle, or one token of one module and
        /// declaring type. A generic method instantiated over other types is
        /// the same only when its definition is and every type argument is: the
        /// token of an instantiation is its definition's, so two instantiations
        /// of one definition would otherwise be taken for one method.
        /// </summary>
        public static bool SameMethod(MethodBase first, MethodBase second)
        {
            if (first == null || second == null)
                return false;

            if (first == second)
                return true;

            MethodInfo firstMethod = first as MethodInfo;
            MethodInfo secondMethod = second as MethodInfo;
            bool firstGeneric = firstMethod != null && firstMethod.IsGenericMethod;
            bool secondGeneric = secondMethod != null && secondMethod.IsGenericMethod;
            if (firstGeneric != secondGeneric)
                return false;

            if (firstGeneric)
            {
                bool firstDefinition = firstMethod.IsGenericMethodDefinition;
                if (firstDefinition != secondMethod.IsGenericMethodDefinition)
                    return false;

                if (!firstDefinition)
                {
                    Type[] firstArguments = firstMethod.GetGenericArguments();
                    Type[] secondArguments = secondMethod.GetGenericArguments();
                    if (firstArguments.Length != secondArguments.Length ||
                        !SameMethod(firstMethod.GetGenericMethodDefinition(), secondMethod.GetGenericMethodDefinition()))
                    {
                        return false;
                    }

                    for (int index = 0; index < firstArguments.Length; index++)
                    {
                        if (firstArguments[index] != secondArguments[index])
                            return false;
                    }

                    return true;
                }
            }

            return first.MetadataToken == second.MetadataToken && first.Module == second.Module &&
                   first.DeclaringType == second.DeclaringType;
        }

        private static MethodInfo FindClosureHandler(PresentationHandlerShape shape, out string refusal)
        {
            refusal = null;
            MethodInfo found = null;
            foreach (Type closure in shape.NodeType.GetNestedTypes(AllMembers))
            {
                if (!closure.IsDefined(typeof(CompilerGeneratedAttribute), false))
                    continue;

                foreach (MethodInfo method in closure.GetMethods(AllMembers | BindingFlags.DeclaredOnly))
                {
                    if (!method.Name.StartsWith(ClosureHandlerPrefix, StringComparison.Ordinal) ||
                        method.ReturnType != typeof(void))
                    {
                        continue;
                    }

                    // The other closures of a node, such as a completion
                    // callback, take no flow and are not its input handler.
                    ParameterInfo[] parameters = method.GetParameters();
                    if (parameters.Length != 1 || parameters[0].ParameterType != shape.FlowType)
                        continue;

                    if (found != null)
                    {
                        refusal = "more than one closure handler takes the flow";
                        return null;
                    }

                    if (!HasCapturedFields(closure, shape.CapturedFields))
                    {
                        refusal = "the handler's captured fields changed";
                        return null;
                    }

                    found = method;
                }
            }

            if (found == null)
                refusal = "no closure handler takes the flow";
            return found;
        }

        private static MethodInfo FindNamedHandler(PresentationHandlerShape shape, out string refusal)
        {
            refusal = null;
            MethodInfo method;
            try
            {
                method = shape.NodeType.GetMethod(
                    shape.NamedHandler,
                    AllMembers | BindingFlags.DeclaredOnly,
                    null,
                    new[] { shape.FlowType },
                    null);
            }
            catch (AmbiguousMatchException)
            {
                method = null;
            }

            if (method == null)
                refusal = "the node declares no " + shape.NamedHandler + " that takes the flow";
            return method;
        }

        private static bool HasCapturedFields(Type closure, PresentationHandlerCapturedField[] expected)
        {
            FieldInfo[] fields = closure.GetFields(AllMembers | BindingFlags.DeclaredOnly);
            if (fields.Length != expected.Length)
                return false;

            var remaining = new List<PresentationHandlerCapturedField>(expected);
            foreach (FieldInfo field in fields)
            {
                if (field.IsStatic)
                    return false;

                int index = remaining.FindIndex(item => item.Name == field.Name && item.FieldType == field.FieldType);
                if (index < 0)
                    return false;
                remaining.RemoveAt(index);
            }

            return remaining.Count == 0;
        }

        private static bool Contains(MethodBase[] methods, MethodBase wanted)
        {
            foreach (MethodBase method in methods)
            {
                if (SameMethod(method, wanted))
                    return true;
            }

            return false;
        }

        private static string Describe(MethodBase method)
        {
            string name = (method.DeclaringType == null ? "" : method.DeclaringType.Name + ".") + method.Name;
            MethodInfo generic = method as MethodInfo;
            if (generic == null || !generic.IsGenericMethod || generic.IsGenericMethodDefinition)
                return name;

            var arguments = new List<string>();
            foreach (Type argument in generic.GetGenericArguments())
                arguments.Add(argument.Name);
            return name + "<" + string.Join(",", arguments.ToArray()) + ">";
        }

        private static int OperandSize(OperandType type, byte[] il, int position)
        {
            switch (type)
            {
                case OperandType.InlineNone:
                    return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    return 1;
                case OperandType.InlineVar:
                    return 2;
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineI:
                case OperandType.InlineMethod:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR:
                    return 4;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    return 8;
                case OperandType.InlineSwitch:
                    if (position + 4 > il.Length)
                        return -1;
                    int count = BitConverter.ToInt32(il, position);
                    return count < 0 || count > (il.Length - position - 4) / 4 ? -1 : 4 + 4 * count;
                default:
                    return -1;
            }
        }
    }
}
