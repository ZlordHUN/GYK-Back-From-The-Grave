using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FlowCanvas;
using FlowCanvas.Nodes;
using NodeCanvas.Framework;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    internal enum LocalNativeFlowUiKind : byte
    {
        SpeechDisappearance = 1,
        MultiAnswerSelection = 2
    }

    internal interface ILocalNativeFlowUiReceipt
    {
        LocalNativeFlowUiKind Kind { get; }
        Delegate Continuation { get; }
        MyFlowNode Node { get; }
        WorldGameObject SourceWorldGameObject { get; }
        Graph Graph { get; }
        FlowScriptController Controller { get; }
        FlowInput Input { get; }
        FlowHandler InputHandler { get; }
        bool IsCurrent();
    }

    /// <summary>
    /// A passive receipt connecting one native GUI continuation to the exact
    /// FlowCanvas node and registered In callback that created it. This does
    /// not grant actor, session, world, or Unity-object lifetime authority.
    /// </summary>
    internal sealed class LocalNativeFlowUiProvenance : ILocalNativeFlowUiReceipt
    {
        // These fingerprints were reviewed against the installed image whose
        // closure layouts and callback custody are admitted below. A game image
        // change requires a fresh native IL review before these are changed.
        private const string AssemblyCSharpSha256 =
            "e72e4270e4b88dd0a87ca23c9cf1750aec4c4a0fedb40b6d2dae7902fc9c7fd8";
        private const string EarlierAssemblyCSharpFirstpassSha256 =
            "9dc6def3b7715dd27eeb168ddc0af47e31c6f38d3fbee24bf592899392026498";
        private const string CurrentAssemblyCSharpFirstpassSha256 =
            "c3f69fcebd4187059d43a4e824eed4909d3d90e32570e8943aae92f50a157a1e";
        private static readonly Guid AssemblyCSharpMvid =
            new Guid("6f50b8e7-156b-49ac-bbe8-7505894b2364");
        private static readonly Guid EarlierAssemblyCSharpFirstpassMvid =
            new Guid("7b81560f-fee5-4bdd-ac8c-058e486c8a3f");
        private static readonly Guid CurrentAssemblyCSharpFirstpassMvid =
            new Guid("8109471b-1fe3-40ef-9451-eeb5c9bee350");

        private const string FlowTalkRegisterPortsIlSha256 =
            "fd304e54d517f0266a0f83bc766de9e92970ca3f82cddc5ea9b15940f6a082b0";
        private const string FlowTalkInHandlerIlSha256 =
            "d49782fe058307eae006d14259e0f9bbf2089fdc5358ed3ce9051bb36f153c68";
        private const string FlowTalkDirectOnSaidIlSha256 =
            "98d9658dccb445bd5800d27c29f3e24c30715b5b2a9e2b2b2f2bf8af37151a61";
        private const string FlowTalkActionIlSha256 =
            "0080f31cea3a3de657f6ac3eae823f748b5a1eb3930e20970a4b539065157176";
        private const string FlowTalkSpeechContinuationIlSha256 =
            "1efddff71499229be265ab2b54a0a0e2466eff82c45ed4670feff1f7f832e19f";
        private const string FlowTalkAfterAnimationIlSha256 =
            "e78c4ca6bf7594537c0aabf1f6d2e94be0d6cca8232ba5776039095cecc599f2";
        private const string FlowTalkAnimationCompletionIlSha256 =
            "98d9658dccb445bd5800d27c29f3e24c30715b5b2a9e2b2b2f2bf8af37151a61";
        private const string WorldGameObjectSayIlSha256 =
            "77d8de8ea907fc0c69d528fb32680f893a34ccd2d38dd3354b747cb0e681ed08";
        private const string SpeechBubbleShowMessageIlSha256 =
            "0176d751aac3be648ef76f2e3efd7058dda0f898b3f0088b277abf58b3ab0c54";
        private const string FlowMultiAnswerRegisterPortsIlSha256 =
            "2e6d6b7e801436bf3548aceaf5a8d133605cf9eb02a2593cb107b33164aee96d";
        private const string FlowMultiAnswerInHandlerIlSha256 =
            "0efab32e669b41bfc1d99a27d360b2c1b4a1c1b9b5420f2c7d91b02437baeef0";
        private const string FlowMultiAnswerChosenIlSha256 =
            "657c60c2dde7eea2e7948ab99035b4e4e42156c3c2d7b18a6385b48e9ac1ad99";
        private const string WorldGameObjectShowMultianswerIlSha256 =
            "f9df1f364d37367c0df87310461f6a84e2b0c7746cc3a2d57157260527062855";
        private const string WorldGameObjectMultianswerWrapperIlSha256 =
            "9694559fa5106a62473e929fd0d17e368179cf7fb0830b31a17eff730c5c4c07";
        private const string MultiAnswerShowAnswersIlSha256 =
            "a7a85b542e72af938bb3eaf6f85c01a0821ac5549872021beb8aae45062af1ee";
        private const string FlowNodeAddFlowInputIlSha256 =
            "7b268c7513c64616e73dbbf0e2dcbe3796d4a9741da87b7e81abdcd7db80d71e";
        private const string FlowInputConstructorIlSha256 =
            "dd18b34491d201729ca8a808034bc4689b4b88ed12d79d853d416ca32127e73f";
        private const string PortConstructorIlSha256 =
            "bdd7cc73694d555f10a76cf49e6d09cbbc476dd0e8e38c3e97e4f9bb1f521290";

        private const BindingFlags DeclaredInstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags DeclaredAllMembers = DeclaredInstanceMembers |
            BindingFlags.Static;

        private static readonly object ContractGate = new object();
        private static NativeContract nativeContract;
        private static bool nativeContractResolved;

        private readonly LocalNativeFlowUiKind kind;

        private LocalNativeFlowUiProvenance(
            LocalNativeFlowUiKind kind,
            Delegate continuation,
            object callbackClosure,
            object registrationClosure,
            Delegate intermediateContinuation,
            object intermediateClosure,
            Action cachedAnimationCompletion,
            MyFlowNode node,
            WorldGameObject sourceWorldGameObject,
            Graph graph,
            FlowScriptController controller,
            FlowInput input,
            FlowHandler inputHandler)
        {
            this.kind = kind;
            Continuation = continuation;
            CallbackClosure = callbackClosure;
            RegistrationClosure = registrationClosure;
            IntermediateContinuation = intermediateContinuation;
            IntermediateClosure = intermediateClosure;
            CachedAnimationCompletion = cachedAnimationCompletion;
            Node = node;
            SourceWorldGameObject = sourceWorldGameObject;
            Graph = graph;
            Controller = controller;
            Input = input;
            InputHandler = inputHandler;
        }

        public LocalNativeFlowUiKind Kind => kind;
        public Delegate Continuation { get; }
        public MyFlowNode Node { get; }
        public WorldGameObject SourceWorldGameObject { get; }
        public Graph Graph { get; }
        public FlowScriptController Controller { get; }
        public FlowInput Input { get; }
        public FlowHandler InputHandler { get; }

        private object CallbackClosure { get; }
        private object RegistrationClosure { get; }
        private Delegate IntermediateContinuation { get; }
        private object IntermediateClosure { get; }
        private Action CachedAnimationCompletion { get; }

        /// <summary>
        /// Re-resolves the exact native chain and requires all captured objects
        /// to remain identical. Unity component liveness, same-GameObject
        /// checks, CustomFlowScript identity, and running/unpaused policy belong
        /// to the caller because this receipt is also verified detached from
        /// Unity in the native companion probe. Native schema, loaded-module
        /// MVIDs, file hashes, and custody-method IL hashes are admitted once
        /// and cached for this process. This relies on the supported host's
        /// file-backed CLR loading assumption: the loaded game modules and
        /// their Assembly.Location files are not replaced after admission.
        /// </summary>
        public bool IsCurrent()
        {
            return TryResolve(Continuation, out LocalNativeFlowUiProvenance current) &&
                current.kind == kind &&
                ReferenceEquals(current.Continuation, Continuation) &&
                ReferenceEquals(current.CallbackClosure, CallbackClosure) &&
                ReferenceEquals(current.RegistrationClosure, RegistrationClosure) &&
                ReferenceEquals(current.IntermediateContinuation, IntermediateContinuation) &&
                ReferenceEquals(current.IntermediateClosure, IntermediateClosure) &&
                ReferenceEquals(current.CachedAnimationCompletion, CachedAnimationCompletion) &&
                ReferenceEquals(current.Node, Node) &&
                ReferenceEquals(current.SourceWorldGameObject, SourceWorldGameObject) &&
                ReferenceEquals(current.Graph, Graph) &&
                ReferenceEquals(current.Controller, Controller) &&
                ReferenceEquals(current.Input, Input) &&
                ReferenceEquals(current.InputHandler, InputHandler);
        }

        /// <summary>
        /// Accept only the installed speech-disappearance or multi-answer
        /// callback shape after proving the exact native image, compiler
        /// closure schema, and registered In-handler relationship.
        /// </summary>
        internal static bool TryResolve(
            Delegate guiContinuation,
            out LocalNativeFlowUiProvenance evidence)
        {
            evidence = null;
            if (ReferenceEquals(guiContinuation, null) ||
                guiContinuation.GetInvocationList().Length != 1 ||
                !TryGetNativeContract(out NativeContract contract))
            {
                return false;
            }

            try
            {
                if (!TryResolveCallback(guiContinuation, contract,
                        out LocalNativeFlowUiKind kind,
                        out object callbackClosure,
                        out object registrationClosure,
                        out Delegate intermediateContinuation,
                        out object intermediateClosure,
                        out Action cachedAnimationCompletion,
                        out MyFlowNode node,
                        out WorldGameObject sourceWorldGameObject,
                        out MethodInfo expectedHandler))
                {
                    return false;
                }

                if (!TryReadCurrentNativeBinding(node, registrationClosure,
                        expectedHandler, out Graph graph,
                        out FlowScriptController controller,
                        out FlowInput input,
                        out FlowHandler inputHandler))
                {
                    return false;
                }

                evidence = new LocalNativeFlowUiProvenance(
                    kind, guiContinuation, callbackClosure, registrationClosure,
                    intermediateContinuation, intermediateClosure,
                    cachedAnimationCompletion,
                    node, sourceWorldGameObject, graph, controller, input, inputHandler);
                return true;
            }
            catch (Exception)
            {
                evidence = null;
                return false;
            }
        }

        private static bool TryResolveCallback(
            Delegate continuation,
            NativeContract contract,
            out LocalNativeFlowUiKind kind,
            out object callbackClosure,
            out object registrationClosure,
            out Delegate intermediateContinuation,
            out object intermediateClosure,
            out Action cachedAnimationCompletion,
            out MyFlowNode node,
            out WorldGameObject sourceWorldGameObject,
            out MethodInfo expectedHandler)
        {
            kind = 0;
            callbackClosure = null;
            registrationClosure = null;
            intermediateContinuation = null;
            intermediateClosure = null;
            cachedAnimationCompletion = null;
            node = null;
            sourceWorldGameObject = null;
            expectedHandler = null;

            if (continuation == null || contract == null ||
                continuation.GetInvocationList().Length != 1)
            {
                return false;
            }

            MethodInfo method = continuation.Method;
            object target = continuation.Target;
            if (method == null || ReferenceEquals(target, null) ||
                method.IsStatic || method.ContainsGenericParameters)
            {
                return false;
            }

            if (continuation.GetType() == typeof(GJCommons.VoidDelegate) &&
                contract.SpeechContinuation == method &&
                target.GetType() == contract.SpeechContinuation.DeclaringType)
            {
                Delegate continuationCache = contract.SpeechContinuationCacheField
                    .GetValue(target) as Delegate;
                Action onSaid = contract.SpeechOnSaidField.GetValue(target) as Action;
                if (!ReferenceEquals(continuationCache, continuation) ||
                    ReferenceEquals(onSaid, null) ||
                    onSaid.GetInvocationList().Length != 1 ||
                    !ReferenceEquals(onSaid.Target, target) ||
                    (onSaid.Method != contract.SpeechDirectOnSaid &&
                     onSaid.Method != contract.SpeechAfterAnimation))
                {
                    return false;
                }

                Action cachedCompletion = contract.SpeechAnimationCompletionCacheField
                    .GetValue(target) as Action;
                if (!ReferenceEquals(cachedCompletion, null) &&
                    (onSaid.Method != contract.SpeechAfterAnimation ||
                     cachedCompletion.GetInvocationList().Length != 1 ||
                     cachedCompletion.Method != contract.SpeechAnimationCompletion ||
                     !ReferenceEquals(cachedCompletion.Target, target)))
                {
                    return false;
                }

                object outer = contract.SpeechContinuationOuterField.GetValue(target);
                if (ReferenceEquals(outer, null) ||
                    outer.GetType() != contract.SpeechRegistrationClosure)
                {
                    return false;
                }

                node = contract.SpeechNodeField.GetValue(outer) as Flow_Talk;
                sourceWorldGameObject = contract.SpeechSourceWorldGameObjectField
                    .GetValue(target) as WorldGameObject;
                if (ReferenceEquals(node, null) || node.GetType() != typeof(Flow_Talk) ||
                    ReferenceEquals(sourceWorldGameObject, null))
                    return false;

                kind = LocalNativeFlowUiKind.SpeechDisappearance;
                callbackClosure = target;
                registrationClosure = outer;
                intermediateContinuation = onSaid;
                intermediateClosure = onSaid.Target;
                cachedAnimationCompletion = cachedCompletion;
                expectedHandler = contract.SpeechInputHandler;
                return true;
            }

            if (continuation.GetType() == typeof(MultiAnswerGUI.MultiAnswerResult) &&
                contract.MultiAnswerWrapper == method &&
                target.GetType() == contract.MultiAnswerWrapper.DeclaringType)
            {
                sourceWorldGameObject = contract.MultiAnswerSourceWorldGameObjectField
                    .GetValue(target) as WorldGameObject;
                Delegate chosen = contract.MultiAnswerChosenField.GetValue(target) as Delegate;
                if (ReferenceEquals(chosen, null) || chosen.GetType() !=
                        typeof(MultiAnswerGUI.MultiAnswerResult) ||
                    chosen.GetInvocationList().Length != 1 ||
                    chosen.Method != contract.MultiAnswerChosen ||
                    ReferenceEquals(chosen.Target, null) ||
                    chosen.Target.GetType() != contract.MultiAnswerChosen.DeclaringType ||
                    ReferenceEquals(sourceWorldGameObject, null))
                {
                    return false;
                }

                object outer = contract.MultiAnswerChosenOuterField.GetValue(chosen.Target);
                if (ReferenceEquals(outer, null) ||
                    outer.GetType() != contract.MultiAnswerRegistrationClosure)
                {
                    return false;
                }

                node = contract.MultiAnswerNodeField.GetValue(outer) as Flow_MultiAnswer;
                if (ReferenceEquals(node, null) || node.GetType() != typeof(Flow_MultiAnswer))
                    return false;

                kind = LocalNativeFlowUiKind.MultiAnswerSelection;
                callbackClosure = target;
                registrationClosure = outer;
                intermediateContinuation = chosen;
                intermediateClosure = chosen.Target;
                expectedHandler = contract.MultiAnswerInputHandler;
                return true;
            }

            return false;
        }

        private static bool TryReadCurrentNativeBinding(
            MyFlowNode node,
            object registrationClosure,
            MethodInfo expectedHandler,
            out Graph graph,
            out FlowScriptController controller,
            out FlowInput input,
            out FlowHandler inputHandler)
        {
            graph = null;
            controller = null;
            input = null;
            inputHandler = null;
            if (ReferenceEquals(node, null) || ReferenceEquals(registrationClosure, null) ||
                expectedHandler == null || node.GetType() != expectedHandler.DeclaringType?.DeclaringType)
            {
                return false;
            }

            Dictionary<string, Port> ports = NativeContract.FlowInputPortsField
                .GetValue(node) as Dictionary<string, Port>;
            if (ports == null || !ports.TryGetValue("In", out Port currentPort) ||
                currentPort == null || currentPort.GetType() != typeof(FlowInput))
            {
                return false;
            }

            input = (FlowInput)currentPort;
            if (!ReferenceEquals(NativeContract.FlowPortParentField.GetValue(input), node) ||
                !string.Equals(NativeContract.FlowPortIdField.GetValue(input) as string,
                    "In", StringComparison.Ordinal))
            {
                input = null;
                return false;
            }

            inputHandler = NativeContract.FlowInputPointerField.GetValue(input) as FlowHandler;
            if (ReferenceEquals(inputHandler, null) ||
                inputHandler.GetInvocationList().Length != 1 ||
                inputHandler.Method != expectedHandler ||
                !ReferenceEquals(inputHandler.Target, registrationClosure))
            {
                input = null;
                inputHandler = null;
                return false;
            }

            graph = NativeContract.NodeGraphField.GetValue(node) as Graph;
            if (ReferenceEquals(graph, null) || graph.GetType() != typeof(FlowScript))
            {
                graph = null;
                input = null;
                inputHandler = null;
                return false;
            }

            controller = NativeContract.GraphAgentField.GetValue(graph) as FlowScriptController;
            if (ReferenceEquals(controller, null) ||
                controller.GetType() != typeof(FlowScriptController) ||
                !ReferenceEquals(controller.graph, graph) ||
                !ReferenceEquals(controller.graph.agent, controller))
            {
                graph = null;
                controller = null;
                input = null;
                inputHandler = null;
                return false;
            }

            return true;
        }

        private static bool TryGetNativeContract(out NativeContract contract)
        {
            lock (ContractGate)
            {
                if (!nativeContractResolved)
                {
                    nativeContractResolved = true;
                    try
                    {
                        if (NativeContract.TryCreate(out NativeContract created))
                            nativeContract = created;
                    }
                    catch (Exception)
                    {
                        nativeContract = null;
                    }
                }

                contract = nativeContract;
                return contract != null;
            }
        }

        private sealed class NativeContract
        {
            internal static readonly FieldInfo FlowInputPortsField;
            internal static readonly FieldInfo FlowPortParentField;
            internal static readonly FieldInfo FlowPortIdField;
            internal static readonly FieldInfo FlowInputPointerField;
            internal static readonly FieldInfo NodeGraphField;
            internal static readonly FieldInfo GraphAgentField;
            internal static readonly MethodInfo FlowNodeAddFlowInputMethod;
            internal static readonly ConstructorInfo FlowInputConstructor;
            internal static readonly ConstructorInfo PortConstructor;

            static NativeContract()
            {
                FlowInputPortsField = RequireField(typeof(FlowNode), "inputPorts",
                    typeof(Dictionary<string, Port>));
                FlowPortParentField = RequireField(typeof(Port), "<parent>k__BackingField",
                    typeof(FlowNode));
                FlowPortIdField = RequireField(typeof(Port), "<ID>k__BackingField",
                    typeof(string));
                FlowInputPointerField = RequireField(typeof(FlowInput), "<pointer>k__BackingField",
                    typeof(FlowHandler));
                NodeGraphField = RequireField(typeof(Node), "_graph", typeof(Graph));
                GraphAgentField = RequireField(typeof(Graph), "_agent", typeof(UnityEngine.Component));
                FlowNodeAddFlowInputMethod = RequireMethod(typeof(FlowNode), "AddFlowInput",
                    typeof(FlowInput), false, typeof(string), typeof(FlowHandler),
                    typeof(string));
                FlowInputConstructor = RequireConstructor(typeof(FlowInput),
                    typeof(FlowNode), typeof(string), typeof(string), typeof(FlowHandler));
                PortConstructor = RequireConstructor(typeof(Port),
                    typeof(FlowNode), typeof(string), typeof(string));
            }

            private NativeContract(
                Type speechRegistrationClosure,
                Type speechContinuationClosure,
                MethodInfo speechInputHandler,
                MethodInfo speechContinuation,
                FieldInfo speechNodeField,
                FieldInfo speechContinuationOuterField,
                FieldInfo speechSourceWorldGameObjectField,
                FieldInfo speechContinuationCacheField,
                FieldInfo speechOnSaidField,
                FieldInfo speechAnimationCompletionCacheField,
                MethodInfo speechDirectOnSaid,
                MethodInfo speechAction,
                MethodInfo speechAfterAnimation,
                MethodInfo speechAnimationCompletion,
                Type multiAnswerRegistrationClosure,
                Type multiAnswerChosenClosure,
                MethodInfo multiAnswerInputHandler,
                MethodInfo multiAnswerChosen,
                FieldInfo multiAnswerNodeField,
                FieldInfo multiAnswerChosenOuterField,
                Type multiAnswerWrapperClosure,
                MethodInfo multiAnswerWrapper,
                FieldInfo multiAnswerChosenField,
                FieldInfo multiAnswerSourceWorldGameObjectField,
                MethodInfo flowTalkRegisterPorts,
                MethodInfo flowMultiAnswerRegisterPorts,
                MethodInfo worldGameObjectSay,
                MethodInfo speechShowMessage,
                MethodInfo worldGameObjectShowMultianswer,
                MethodInfo multiAnswerShowAnswers)
            {
                SpeechRegistrationClosure = speechRegistrationClosure;
                SpeechContinuationClosure = speechContinuationClosure;
                SpeechInputHandler = speechInputHandler;
                SpeechContinuation = speechContinuation;
                SpeechNodeField = speechNodeField;
                SpeechContinuationOuterField = speechContinuationOuterField;
                SpeechSourceWorldGameObjectField = speechSourceWorldGameObjectField;
                SpeechContinuationCacheField = speechContinuationCacheField;
                SpeechOnSaidField = speechOnSaidField;
                SpeechAnimationCompletionCacheField = speechAnimationCompletionCacheField;
                SpeechDirectOnSaid = speechDirectOnSaid;
                SpeechAction = speechAction;
                SpeechAfterAnimation = speechAfterAnimation;
                SpeechAnimationCompletion = speechAnimationCompletion;
                MultiAnswerRegistrationClosure = multiAnswerRegistrationClosure;
                MultiAnswerChosenClosure = multiAnswerChosenClosure;
                MultiAnswerInputHandler = multiAnswerInputHandler;
                MultiAnswerChosen = multiAnswerChosen;
                MultiAnswerNodeField = multiAnswerNodeField;
                MultiAnswerChosenOuterField = multiAnswerChosenOuterField;
                MultiAnswerWrapperClosure = multiAnswerWrapperClosure;
                MultiAnswerWrapper = multiAnswerWrapper;
                MultiAnswerChosenField = multiAnswerChosenField;
                MultiAnswerSourceWorldGameObjectField = multiAnswerSourceWorldGameObjectField;
                FlowTalkRegisterPorts = flowTalkRegisterPorts;
                FlowMultiAnswerRegisterPorts = flowMultiAnswerRegisterPorts;
                WorldGameObjectSay = worldGameObjectSay;
                SpeechShowMessage = speechShowMessage;
                WorldGameObjectShowMultianswer = worldGameObjectShowMultianswer;
                MultiAnswerShowAnswers = multiAnswerShowAnswers;
            }

            internal Type SpeechRegistrationClosure { get; }
            internal Type SpeechContinuationClosure { get; }
            internal MethodInfo SpeechInputHandler { get; }
            internal MethodInfo SpeechContinuation { get; }
            internal FieldInfo SpeechNodeField { get; }
            internal FieldInfo SpeechContinuationOuterField { get; }
            internal FieldInfo SpeechSourceWorldGameObjectField { get; }
            internal FieldInfo SpeechContinuationCacheField { get; }
            internal FieldInfo SpeechOnSaidField { get; }
            internal FieldInfo SpeechAnimationCompletionCacheField { get; }
            internal MethodInfo SpeechDirectOnSaid { get; }
            internal MethodInfo SpeechAction { get; }
            internal MethodInfo SpeechAfterAnimation { get; }
            internal MethodInfo SpeechAnimationCompletion { get; }
            internal Type MultiAnswerRegistrationClosure { get; }
            internal Type MultiAnswerChosenClosure { get; }
            internal MethodInfo MultiAnswerInputHandler { get; }
            internal MethodInfo MultiAnswerChosen { get; }
            internal FieldInfo MultiAnswerNodeField { get; }
            internal FieldInfo MultiAnswerChosenOuterField { get; }
            internal Type MultiAnswerWrapperClosure { get; }
            internal MethodInfo MultiAnswerWrapper { get; }
            internal FieldInfo MultiAnswerChosenField { get; }
            internal FieldInfo MultiAnswerSourceWorldGameObjectField { get; }
            internal MethodInfo FlowTalkRegisterPorts { get; }
            internal MethodInfo FlowMultiAnswerRegisterPorts { get; }
            internal MethodInfo WorldGameObjectSay { get; }
            internal MethodInfo SpeechShowMessage { get; }
            internal MethodInfo WorldGameObjectShowMultianswer { get; }
            internal MethodInfo MultiAnswerShowAnswers { get; }

            internal static bool TryCreate(out NativeContract contract)
            {
                contract = null;
                Assembly assemblyCSharp = typeof(Flow_Talk).Assembly;
                Assembly assemblyCSharpFirstpass = typeof(FlowInput).Assembly;
                if (!IsSupportedImage(assemblyCSharp, AssemblyCSharpSha256,
                        AssemblyCSharpMvid) ||
                    !IsSupportedFirstpassImage(assemblyCSharpFirstpass) ||
                    typeof(Flow_Talk).Assembly.GetName().Name != "Assembly-CSharp" ||
                    typeof(FlowInput).Assembly.GetName().Name != "Assembly-CSharp-firstpass")
                {
                    return false;
                }

                Type speechRegistration = RequireNestedType(typeof(Flow_Talk),
                    "<>c__DisplayClass5_0");
                Type speechContinuationClosure = RequireNestedType(typeof(Flow_Talk),
                    "<>c__DisplayClass5_1");
                MethodInfo speechInputHandler = RequireMethod(speechRegistration,
                    "<RegisterPorts>b__1", typeof(void), false, typeof(Flow));
                MethodInfo speechContinuation = RequireMethod(speechContinuationClosure,
                    "<RegisterPorts>b__4", typeof(void), false);
                MethodInfo speechDirectOnSaid = RequireMethod(speechContinuationClosure,
                    "<RegisterPorts>b__2", typeof(void), false);
                MethodInfo speechAction = RequireMethod(speechContinuationClosure,
                    "<RegisterPorts>b__3", typeof(void), false);
                MethodInfo speechAfterAnimation = RequireMethod(speechContinuationClosure,
                    "<RegisterPorts>b__5", typeof(void), false);
                MethodInfo speechAnimationCompletion = RequireMethod(
                    speechContinuationClosure, "<RegisterPorts>b__6", typeof(void), false);
                FieldInfo speechNode = RequireField(speechRegistration, "<>4__this",
                    typeof(Flow_Talk));
                FieldInfo speechOuter = RequireField(speechContinuationClosure,
                    "CS$<>8__locals1", speechRegistration);
                FieldInfo speechSourceWorldGameObject = RequireField(
                    speechContinuationClosure, "obj_wgo", typeof(WorldGameObject));
                FieldInfo speechContinuationCache = RequireField(
                    speechContinuationClosure, "<>9__4", typeof(GJCommons.VoidDelegate));
                FieldInfo speechOnSaid = RequireField(speechContinuationClosure,
                    "on_said", typeof(Action));
                FieldInfo speechAnimationCompletionCache = RequireField(
                    speechContinuationClosure, "<>9__6", typeof(Action));

                Type multiRegistration = RequireNestedType(typeof(Flow_MultiAnswer),
                    "<>c__DisplayClass1_0");
                Type multiChosenClosure = RequireNestedType(typeof(Flow_MultiAnswer),
                    "<>c__DisplayClass1_1");
                MethodInfo multiInputHandler = RequireMethod(multiRegistration,
                    "<RegisterPorts>b__0", typeof(void), false, typeof(Flow));
                MethodInfo multiChosen = RequireMethod(multiChosenClosure,
                    "<RegisterPorts>b__1", typeof(void), false, typeof(string));
                FieldInfo multiNode = RequireField(multiRegistration, "<>4__this",
                    typeof(Flow_MultiAnswer));
                FieldInfo multiChosenOuter = RequireField(multiChosenClosure,
                    "CS$<>8__locals1", multiRegistration);

                Type multiWrapperClosure = RequireNestedType(typeof(WorldGameObject),
                    "<>c__DisplayClass246_0");
                MethodInfo multiWrapper = RequireMethod(multiWrapperClosure,
                    "<ShowMultianswer>b__0", typeof(void), false, typeof(string));
                FieldInfo chosenField = RequireField(multiWrapperClosure, "on_chosen",
                    typeof(MultiAnswerGUI.MultiAnswerResult));
                FieldInfo multiAnswerSourceWorldGameObject = RequireField(
                    multiWrapperClosure, "<>4__this", typeof(WorldGameObject));

                MethodInfo flowTalkRegisterPorts = RequireMethod(
                    typeof(Flow_Talk), "RegisterPorts", typeof(void), false);
                MethodInfo flowMultiAnswerRegisterPorts = RequireMethod(
                    typeof(Flow_MultiAnswer), "RegisterPorts", typeof(void), false);
                MethodInfo worldGameObjectSay = RequireMethod(
                    typeof(WorldGameObject), "Say", typeof(void), false,
                    typeof(string), typeof(GJCommons.VoidDelegate), typeof(bool?),
                    typeof(SpeechBubbleGUI.SpeechBubbleType), typeof(SmartSpeechEngine.VoiceID),
                    typeof(bool), typeof(UnityEngine.Transform));
                MethodInfo speechShowMessage = RequireMethod(
                    typeof(SpeechBubbleGUI), "ShowMessage", typeof(void), true,
                    typeof(long), typeof(string), typeof(UnityEngine.Transform),
                    typeof(GJCommons.VoidDelegate), typeof(bool), typeof(bool),
                    typeof(SpeechBubbleGUI.SpeechBubbleType), typeof(bool),
                    typeof(SmartSpeechEngine.VoiceID));
                MethodInfo worldGameObjectShowMultianswer = RequireMethod(
                    typeof(WorldGameObject), "ShowMultianswer", typeof(void), false,
                    typeof(List<AnswerVisualData>), typeof(MultiAnswerGUI.MultiAnswerResult),
                    typeof(bool?), typeof(GJCommons.VoidDelegate), typeof(WorldGameObject));
                MethodInfo multiAnswerShowAnswers = RequireMethod(
                    typeof(MultiAnswerGUI), "ShowAnswers", typeof(void), true,
                    typeof(List<AnswerVisualData>), typeof(UnityEngine.Transform),
                    typeof(MultiAnswerGUI.MultiAnswerResult), typeof(bool),
                    typeof(GJCommons.VoidDelegate), typeof(WorldGameObject));

                if (!HasExactMethodBody(flowTalkRegisterPorts, FlowTalkRegisterPortsIlSha256) ||
                    !HasExactMethodBody(speechInputHandler, FlowTalkInHandlerIlSha256) ||
                    !HasExactMethodBody(speechDirectOnSaid, FlowTalkDirectOnSaidIlSha256) ||
                    !HasExactMethodBody(speechAction, FlowTalkActionIlSha256) ||
                    !HasExactMethodBody(speechContinuation,
                        FlowTalkSpeechContinuationIlSha256) ||
                    !HasExactMethodBody(speechAfterAnimation,
                        FlowTalkAfterAnimationIlSha256) ||
                    !HasExactMethodBody(speechAnimationCompletion,
                        FlowTalkAnimationCompletionIlSha256) ||
                    !HasExactMethodBody(worldGameObjectSay, WorldGameObjectSayIlSha256) ||
                    !HasExactMethodBody(speechShowMessage,
                        SpeechBubbleShowMessageIlSha256) ||
                    !HasExactMethodBody(flowMultiAnswerRegisterPorts,
                        FlowMultiAnswerRegisterPortsIlSha256) ||
                    !HasExactMethodBody(multiInputHandler,
                        FlowMultiAnswerInHandlerIlSha256) ||
                    !HasExactMethodBody(multiChosen, FlowMultiAnswerChosenIlSha256) ||
                    !HasExactMethodBody(worldGameObjectShowMultianswer,
                        WorldGameObjectShowMultianswerIlSha256) ||
                    !HasExactMethodBody(multiWrapper,
                        WorldGameObjectMultianswerWrapperIlSha256) ||
                    !HasExactMethodBody(multiAnswerShowAnswers,
                        MultiAnswerShowAnswersIlSha256) ||
                    !HasExactMethodBody(FlowNodeAddFlowInputMethod,
                        FlowNodeAddFlowInputIlSha256) ||
                    !HasExactMethodBody(FlowInputConstructor,
                        FlowInputConstructorIlSha256) ||
                    !HasExactMethodBody(PortConstructor, PortConstructorIlSha256))
                {
                    return false;
                }

                contract = new NativeContract(
                    speechRegistration, speechContinuationClosure,
                    speechInputHandler, speechContinuation, speechNode, speechOuter,
                    speechSourceWorldGameObject, speechContinuationCache, speechOnSaid,
                    speechAnimationCompletionCache, speechDirectOnSaid, speechAction,
                    speechAfterAnimation, speechAnimationCompletion,
                    multiRegistration, multiChosenClosure, multiInputHandler,
                    multiChosen, multiNode, multiChosenOuter, multiWrapperClosure,
                    multiWrapper, chosenField, multiAnswerSourceWorldGameObject,
                    flowTalkRegisterPorts, flowMultiAnswerRegisterPorts,
                    worldGameObjectSay, speechShowMessage,
                    worldGameObjectShowMultianswer, multiAnswerShowAnswers);
                return true;
            }

            private static bool IsSupportedImage(
                Assembly assembly, string expectedHash, Guid expectedMvid)
            {
                if (assembly == null || string.IsNullOrEmpty(expectedHash)) return false;
                if (assembly.ManifestModule.ModuleVersionId != expectedMvid) return false;
                string path = assembly.Location;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                using (FileStream stream = File.OpenRead(path))
                using (SHA256 sha256 = SHA256.Create())
                {
                    byte[] digest = sha256.ComputeHash(stream);
                    var hex = new StringBuilder(digest.Length * 2);
                    for (int index = 0; index < digest.Length; index++)
                        hex.Append(digest[index].ToString("x2"));
                    return string.Equals(hex.ToString(), expectedHash,
                        StringComparison.Ordinal);
                }
            }

            private static bool IsSupportedFirstpassImage(Assembly assembly)
            {
                return IsSupportedImage(assembly,
                           EarlierAssemblyCSharpFirstpassSha256,
                           EarlierAssemblyCSharpFirstpassMvid) ||
                    IsSupportedImage(assembly,
                           CurrentAssemblyCSharpFirstpassSha256,
                           CurrentAssemblyCSharpFirstpassMvid);
            }

            private static bool HasExactMethodBody(MethodBase method, string expectedHash)
            {
                if (method == null || string.IsNullOrEmpty(expectedHash)) return false;
                MethodBody body = method.GetMethodBody();
                byte[] il = body?.GetILAsByteArray();
                if (il == null || il.Length == 0) return false;
                using (SHA256 sha256 = SHA256.Create())
                {
                    byte[] digest = sha256.ComputeHash(il);
                    var hex = new StringBuilder(digest.Length * 2);
                    for (int index = 0; index < digest.Length; index++)
                        hex.Append(digest[index].ToString("x2"));
                    return string.Equals(hex.ToString(), expectedHash,
                        StringComparison.Ordinal);
                }
            }

            private static ConstructorInfo RequireConstructor(Type owner, params Type[] parameters)
            {
                ConstructorInfo found = null;
                foreach (ConstructorInfo constructor in owner.GetConstructors(DeclaredInstanceMembers))
                {
                    if (constructor.DeclaringType != owner || constructor.ContainsGenericParameters)
                        continue;
                    ParameterInfo[] actual = constructor.GetParameters();
                    if (actual.Length != parameters.Length) continue;
                    bool exact = true;
                    for (int index = 0; index < actual.Length; index++)
                        if (actual[index].ParameterType != parameters[index]) exact = false;
                    if (!exact) continue;
                    if (found != null)
                        throw new AmbiguousMatchException(owner.FullName + ".ctor");
                    found = constructor;
                }
                return found ?? throw new MissingMethodException(owner.FullName, ".ctor");
            }

            private static Type RequireNestedType(Type parent, string name)
            {
                Type nested = parent?.GetNestedType(name, BindingFlags.NonPublic);
                if (nested == null || nested.DeclaringType != parent || !nested.IsNestedPrivate)
                    throw new MissingMemberException(parent?.FullName, name);
                return nested;
            }

            private static MethodInfo RequireMethod(
                Type owner, string name, Type returnType, bool isStatic,
                params Type[] parameters)
            {
                MethodInfo found = null;
                foreach (MethodInfo method in owner.GetMethods(DeclaredAllMembers))
                {
                    if (method.DeclaringType != owner || method.Name != name ||
                        method.IsStatic != isStatic ||
                        method.ContainsGenericParameters || method.ReturnType != returnType)
                        continue;
                    ParameterInfo[] actual = method.GetParameters();
                    if (actual.Length != parameters.Length) continue;
                    bool exact = true;
                    for (int index = 0; index < actual.Length; index++)
                        if (actual[index].ParameterType != parameters[index]) exact = false;
                    if (!exact) continue;
                    if (found != null) throw new AmbiguousMatchException(owner.FullName + "." + name);
                    found = method;
                }
                return found ?? throw new MissingMethodException(owner.FullName, name);
            }

            private static FieldInfo RequireField(Type owner, string name, Type fieldType)
            {
                FieldInfo field = owner?.GetField(name, DeclaredAllMembers);
                if (field == null || field.DeclaringType != owner || field.IsStatic ||
                    field.IsLiteral || field.FieldType != fieldType)
                    throw new MissingFieldException(owner?.FullName, name);
                return field;
            }
        }

    }
}
