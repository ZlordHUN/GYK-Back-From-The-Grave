using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapIngress
    {
        internal enum NativePayloadClosureLayout
        {
            DirectCapturedFields
        }

        internal sealed class NativePayloadShapes
        {
            internal NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                EncodeShapeEvidence { get; }
            internal NativeShapes Bootstrap;
            internal FieldInfo IntroFirstShow;
            internal MethodInfo SaveGame;
            internal MethodInfo DelayByOneFrame;
            internal MethodInfo AddTimer;
            internal MethodInfo GetNewSlotFilename;
            internal MethodInfo SaveSlotInfoAndData;
            internal MethodInfo SaveGameDelayedAction;
            internal MethodInfo DelayTimerCallback;
            internal MethodInfo SaveGameWriterCompletion;
            internal FieldInfo DelayTimerActionField;
            internal FieldInfo SaveGameWriterCallbackField;
            internal FieldInfo SaveGameWriterSlotField;
            internal FieldInfo SaveGameWriterSaveField;
            internal FieldInfo SaveGameWriterOriginalCallbackField;
            internal FieldInfo SaveGameDelayedSlotField;
            internal FieldInfo SaveGameDelayedSaveField;
            internal FieldInfo SaveGameDelayedOriginalCallbackField;
            internal FieldInfo SaveGameDelayedCachedCompletionField;
            internal NativePayloadClosureLayout ClosureLayout;
            internal MethodInfo DebugLog;
            internal MethodInfo DebugLogError;
            internal FieldInfo SlotFilenameField;
            internal FieldInfo SlotLinkedSaveField;
            internal Type WriterCompletionDeclaringType;
            internal NativeBootstrapNativeConstructionGraph ConstructionGraph;
            internal NativeBootstrapH1ConstructionBackingEvidence H1ConstructionBacking;

            internal NativePayloadShapes() { }

            internal NativePayloadShapes(
                NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                    encodeShapeEvidence)
            {
                EncodeShapeEvidence = encodeShapeEvidence;
            }
        }

        private const string NativePayloadGraphContractVersion =
            "GK-1.3.0-DirectCapture-ModeledShape-v3";

        private const string NativeGraphContractOnNewGame = @"body|game:SaveSlotsMenuGUI::OnNewGame`0(game:GJCommons+VoidDelegate:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=134|init=0
0:newobj|member=method:closure:initial::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
2:ldarg.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
3:stfld|member=field:closure:initial::loaded:game:GJCommons+VoidDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
4:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
5:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
6:stfld|member=field:closure:initial::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
7:ldftn|member=method:callback.initial-action|closure:initial::<OnNewGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
8:newobj|member=method:core:System.Action::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
9:call|member=method:game:GameSave::CreateNewSave`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
10:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractCreateNewSave = @"body|game:GameSave::CreateNewSave`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|init=1|local=0:closure:first-timer:0
0:newobj|member=method:closure:first-timer::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
2:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stfld|member=field:closure:first-timer::on_complete:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:ldstr|member=-|local=-1|operand=-|string=Q3JlYXRlTmV3U2F2ZQ==|float=-|targets=-
6:call|member=method:unity:UnityEngine.Debug::Log`0(core:System.Object:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
7:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
8:newobj|member=method:game:GameSave::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
9:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:call|member=method:game:World::get_player_default_pos`0()->unity:UnityEngine.Vector3|static=1|cc=1|attrs=2198|local=-1|operand=-|string=-|float=-|targets=-
11:stfld|member=field:game:GameSave::player_position:unity:UnityEngine.Vector3:static=0|local=-1|operand=-|string=-|float=-|targets=-
12:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
13:ldc.i4.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
14:ldc.i4|member=-|local=-1|operand=100000|string=-|float=-|targets=-
15:call|member=method:unity:UnityEngine.Random::Range`0(core:System.Int32:in=0:out=0:attrs=0,core:System.Int32:in=0:out=0:attrs=0)->core:System.Int32|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
16:stfld|member=field:game:GameSave::dungeon_seed:core:System.Int32:static=0|local=-1|operand=-|string=-|float=-|targets=-
17:stfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
18:ldc.r4|member=-|local=-1|operand=-|string=-|float=3E4CCCCD|targets=-
19:call|member=method:game:LoadingGUI::SetProgressBar`0(core:System.Single:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
20:ldc.r4|member=-|local=-1|operand=-|string=-|float=00000000|targets=-
21:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
22:ldftn|member=method:callback.first-timer|closure:first-timer::<CreateNewSave>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
23:newobj|member=method:game:GJTimer+VoidDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
24:call|member=method:game:GJTimer::AddTimer`0(core:System.Single:in=0:out=0:attrs=0,game:GJTimer+VoidDelegate:in=0:out=0:attrs=0)->game:GJTimer|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
25:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
26:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractInitialAction = @"body|callback.initial-action|closure:initial::<OnNewGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|init=1|local=0:game:GameSave:0|local=1:game:PlatformSpecific+OnSaveCompleteDelegate:0|local=2:game:PlatformSpecific+OnSaveCompleteDelegate:0
0:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
1:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
2:stfld|member=field:game:MainGame::player:game:WorldGameObject:static=0|local=-1|operand=-|string=-|float=-|targets=-
3:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stsfld|member=field:game:Intro::need_show_first_intro:core:System.Boolean:static=1|local=-1|operand=-|string=-|float=-|targets=-
5:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
6:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
7:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
9:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:ldfld|member=field:closure:initial::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
11:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
12:stloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
13:brtrue.s|member=-|local=-1|operand=22|string=-|float=-|targets=23
14:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
15:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
16:ldftn|member=method:callback.initial-save-complete|closure:initial::<OnNewGame>b__1`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
17:newobj|member=method:game:PlatformSpecific+OnSaveCompleteDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
18:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
19:stloc.2|member=-|local=2|operand=-|string=-|float=-|targets=-
20:stfld|member=field:closure:initial::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
21:ldloc.2|member=-|local=2|operand=-|string=-|float=-|targets=-
22:stloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
23:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
24:ldloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
25:call|member=method:game:PlatformSpecific::SaveGame`0(game:SaveSlotData:in=0:out=0:attrs=0,game:GameSave:in=0:out=0:attrs=0,game:PlatformSpecific+OnSaveCompleteDelegate:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
26:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractInitialSaveComplete = @"body|callback.initial-save-complete|closure:initial::<OnNewGame>b__1`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=131|init=0
0:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
1:ldarg.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
2:stfld|member=field:game:MainGame::save_slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
3:ldsfld|member=field:game:GUIElements::me:game:GUIElements:static=1|local=-1|operand=-|string=-|float=-|targets=-
4:ldfld|member=field:game:GUIElements::hud:game:Hud:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:callvirt|member=method:game:Hud::Hide`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
6:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
7:ldfld|member=field:closure:initial::loaded:game:GJCommons+VoidDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:callvirt|member=method:game:GJCommons+VoidDelegate::Invoke`0()->core:System.Void|static=0|cc=33|attrs=454|local=-1|operand=-|string=-|float=-|targets=-
9:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        // Exact installed compiler forms audited from the pinned Assembly-CSharp
        // image. These alternatives are H1-only; the strict legacy graph keeps
        // the modeled descriptors above unchanged.
        private const string NativeH1CompilerContractOnNewGame = @"body|game:SaveSlotsMenuGUI::OnNewGame`0(untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJCommons+VoidDelegate:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=129|init=0
0:newobj|member=method:closure:initial::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
2:ldarg.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
3:stfld|member=field:closure:initial::loaded:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJCommons+VoidDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
4:ldftn|member=method:callback.initial-action|closure:initial::<OnNewGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
5:newobj|member=method:core:System.Action::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
6:call|member=method:game:GameSave::CreateNewSave`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
7:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeH1CompilerContractInitialAction = @"body|callback.initial-action|closure:initial::<OnNewGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|init=1|local=0:game:PlatformSpecific+OnSaveCompleteDelegate:0
0:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
1:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
2:stfld|member=field:game:MainGame::player:game:WorldGameObject:static=0|local=-1|operand=-|string=-|float=-|targets=-
3:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stsfld|member=field:game:Intro::need_show_first_intro:core:System.Boolean:static=1|local=-1|operand=-|string=-|float=-|targets=-
5:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
6:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
7:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
9:ldfld|member=field:closure:initial::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
10:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
11:brtrue.s|member=-|local=-1|operand=22|string=-|float=-|targets=21
12:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
13:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
14:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
15:ldftn|member=method:callback.initial-save-complete|closure:initial::<OnNewGame>b__1`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
16:newobj|member=method:game:PlatformSpecific+OnSaveCompleteDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
17:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
18:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
19:stfld|member=field:closure:initial::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
20:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
21:call|member=method:game:PlatformSpecific::SaveGame`0(game:SaveSlotData:in=0:out=0:attrs=0,game:GameSave:in=0:out=0:attrs=0,game:PlatformSpecific+OnSaveCompleteDelegate:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
22:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeH1CompilerContractInitialSaveComplete = @"body|callback.initial-save-complete|closure:initial::<OnNewGame>b__1`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=131|init=0
0:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
1:ldarg.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
2:stfld|member=field:game:MainGame::save_slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
3:call|member=method:game:GUIElements::get_me`0()->game:GUIElements|static=1|cc=1|attrs=2198|local=-1|operand=-|string=-|float=-|targets=-
4:ldfld|member=field:game:GUIElements::hud:game:HUD:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:callvirt|member=method:game:HUD::Hide`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
6:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
7:ldfld|member=field:closure:initial::loaded:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJCommons+VoidDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:callvirt|member=method:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJCommons+VoidDelegate::Invoke`0()->core:System.Void|static=0|cc=33|attrs=454|local=-1|operand=-|string=-|float=-|targets=-
9:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeH1CompilerContractCreateNewSave = @"body|game:GameSave::CreateNewSave`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|init=1|local=0:closure:first-timer:0
0:newobj|member=method:closure:first-timer::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
2:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stfld|member=field:closure:first-timer::on_complete:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:ldstr|member=-|local=-1|operand=-|string=Q3JlYXRlTmV3U2F2ZQ==|float=-|targets=-
6:call|member=method:unity:UnityEngine.Debug::Log`0(core:System.Object:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
7:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
8:newobj|member=method:game:GameSave::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
9:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:call|member=method:game:World::get_player_default_pos`0()->unity:UnityEngine.Vector3|static=1|cc=1|attrs=2198|local=-1|operand=-|string=-|float=-|targets=-
11:stfld|member=field:game:GameSave::player_position:unity:UnityEngine.Vector3:static=0|local=-1|operand=-|string=-|float=-|targets=-
12:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
13:ldc.i4.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
14:ldc.i4|member=-|local=-1|operand=100000|string=-|float=-|targets=-
15:call|member=method:unity:UnityEngine.Random::Range`0(core:System.Int32:in=0:out=0:attrs=0,core:System.Int32:in=0:out=0:attrs=0)->core:System.Int32|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
16:stfld|member=field:game:GameSave::dungeon_seed:core:System.Int32:static=0|local=-1|operand=-|string=-|float=-|targets=-
17:stfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
18:ldc.r4|member=-|local=-1|operand=-|string=-|float=3E4CCCCD|targets=-
19:call|member=method:game:LoadingGUI::SetProgressBar`0(core:System.Single:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
20:ldc.r4|member=-|local=-1|operand=-|string=-|float=00000000|targets=-
21:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
22:ldftn|member=method:callback.first-timer|closure:first-timer::<CreateNewSave>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
23:newobj|member=method:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer+VoidDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
24:call|member=method:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer::AddTimer`0(core:System.Single:in=0:out=0:attrs=0,untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer+VoidDelegate:in=0:out=0:attrs=0)->untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
25:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
26:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeH1CompilerContractFirstTimer = @"body|callback.first-timer|closure:first-timer::<CreateNewSave>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|init=1
0:call|member=method:game:GDPoint::RestoreGDPointsState`0()->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
1:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
2:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
3:ldfld|member=field:game:GameSave::map:game:SerializableGameMap:static=0|local=-1|operand=-|string=-|float=-|targets=-
4:callvirt|member=method:game:SerializableGameMap::RestoreSceneToInitialState`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
5:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
6:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
7:callvirt|member=method:game:GameSave::InitPlayersInventory`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
8:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
9:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
10:ldfld|member=field:game:GameSave::quests:game:QuestSystem:static=0|local=-1|operand=-|string=-|float=-|targets=-
11:callvirt|member=method:game:QuestSystem::InitQuestSystem`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
12:ldc.r4|member=-|local=-1|operand=-|string=-|float=3E99999A|targets=-
13:call|member=method:game:LoadingGUI::SetProgressBar`0(core:System.Single:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
14:ldc.r4|member=-|local=-1|operand=-|string=-|float=00000000|targets=-
15:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
16:ldfld|member=field:closure:first-timer::on_complete:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
17:ldftn|member=method:game:ExtentionTools::TryInvoke`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
18:newobj|member=method:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer+VoidDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
19:call|member=method:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer::AddTimer`0(core:System.Single:in=0:out=0:attrs=0,untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer+VoidDelegate:in=0:out=0:attrs=0)->untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
20:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
21:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeH1CompilerContractSaveGame = @"body|game:PlatformSpecific::SaveGame`0(game:SaveSlotData:in=0:out=0:attrs=0,game:GameSave:in=0:out=0:attrs=0,game:PlatformSpecific+OnSaveCompleteDelegate:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|init=1|local=0:closure:save:0
0:newobj|member=method:closure:save::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
2:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
6:ldarg.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
7:stfld|member=field:closure:save::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
9:ldarg.2|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:stfld|member=field:closure:save::held:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
11:ldstr|member=-|local=-1|operand=-|string=U2F2ZUdhbWUsIHNsb3QgPSA=|float=-|targets=-
12:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
13:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
14:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
15:brtrue.s|member=-|local=-1|operand=4|string=-|float=-|targets=19
16:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
17:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
18:br.s|member=-|local=-1|operand=5|string=-|float=-|targets=20
19:callvirt|member=method:core:System.Object::ToString`0()->core:System.String|static=0|cc=33|attrs=454|local=-1|operand=-|string=-|float=-|targets=-
20:ldstr|member=-|local=-1|operand=-|string=LCBmaWxlbmFtZSA9IA==|float=-|targets=-
21:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
22:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
23:brfalse.s|member=-|local=-1|operand=13|string=-|float=-|targets=28
24:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
25:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
26:ldfld|member=field:game:SaveSlotData::filename:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
27:br.s|member=-|local=-1|operand=5|string=-|float=-|targets=29
28:ldstr|member=-|local=-1|operand=-|string=bnVsbA==|float=-|targets=-
29:call|member=method:core:System.String::Concat`0(core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0)->core:System.String|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
30:call|member=method:unity:UnityEngine.Debug::Log`0(core:System.Object:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
31:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
32:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
33:brfalse.s|member=-|local=-1|operand=18|string=-|float=-|targets=40
34:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
35:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
36:call|member=method:game:PlatformSpecific::ShowDiskAccessIndicator`0(game:PlatformSpecific+DiskOperationType:in=0:out=0:attrs=0,core:System.Boolean:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
37:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
38:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
39:callvirt|member=method:game:SaveSlotData::PrepareForSave`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
40:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
41:ldftn|member=method:callback.save-allocation|closure:save::<SaveGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
42:newobj|member=method:core:System.Action::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
43:call|member=method:game:PlatformSpecific::DelayByOneFrame`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
44:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeH1CompilerContractDelayByOneFrame = @"body|game:PlatformSpecific::DelayByOneFrame`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|init=1|local=0:closure:delay:0
0:newobj|member=method:closure:delay::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
2:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stfld|member=field:closure:delay::action:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
6:ldfld|member=field:closure:delay::action:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
7:brtrue.s|member=-|local=-1|operand=1|string=-|float=-|targets=9
8:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-
9:ldc.r4|member=-|local=-1|operand=-|string=-|float=3A83126F|targets=-
10:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
11:ldftn|member=method:callback.delay-timer|closure:delay::<DelayByOneFrame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
12:newobj|member=method:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer+VoidDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
13:call|member=method:untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer::AddTimer`0(core:System.Single:in=0:out=0:attrs=0,untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer+VoidDelegate:in=0:out=0:attrs=0)->untrusted[Assembly-CSharp-firstpass, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null]:GJTimer|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
14:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
15:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeH1CompilerContractAllocator = @"body|callback.save-allocation|closure:save::<SaveGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|init=1|local=0:game:PlatformSpecific+OnSaveCompleteDelegate:0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
2:brtrue.s|member=-|local=-1|operand=60|string=-|float=-|targets=19
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:newobj|member=method:game:SaveSlotData::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
5:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
6:call|member=method:game:PlatformSpecific::GetNewSlotFilename`0()->core:System.String|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
7:stfld|member=field:game:SaveSlotData::filename:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
9:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:ldfld|member=field:closure:save::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
11:stfld|member=field:game:SaveSlotData::linked-save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
12:stfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
13:ldstr|member=-|local=-1|operand=-|string=Q3JlYXRlZCBhIG5ldyBzYXZlIGZpbGVuYW1lID0g|float=-|targets=-
14:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
15:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
16:ldfld|member=field:game:SaveSlotData::filename:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
17:call|member=method:core:System.String::Concat`0(core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0)->core:System.String|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
18:call|member=method:unity:UnityEngine.Debug::Log`0(core:System.Object:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
19:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
20:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
21:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
22:ldfld|member=field:closure:save::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
23:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
24:ldfld|member=field:closure:save::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
25:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
26:brtrue.s|member=-|local=-1|operand=22|string=-|float=-|targets=36
27:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
28:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
29:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
30:ldftn|member=method:callback.save-writer|closure:save::<SaveGame>b__1`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
31:newobj|member=method:game:PlatformSpecific+OnSaveCompleteDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
32:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
33:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
34:stfld|member=field:closure:save::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
35:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
36:call|member=method:game:PlatformSpecific::SaveSlotInfoAndData`0(game:SaveSlotData:in=0:out=0:attrs=0,game:GameSave:in=0:out=0:attrs=0,game:PlatformSpecific+OnSaveCompleteDelegate:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
37:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractFirstTimer = @"body|callback.first-timer|closure:first-timer::<CreateNewSave>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|init=1
0:call|member=method:game:GDPoint::RestoreGDPointsState`0()->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
1:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
2:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
3:ldfld|member=field:game:GameSave::map:game:SerializableGameMap:static=0|local=-1|operand=-|string=-|float=-|targets=-
4:callvirt|member=method:game:SerializableGameMap::RestoreSceneToInitialState`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
5:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
6:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
7:callvirt|member=method:game:GameSave::InitPlayersInventory`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
8:ldsfld|member=field:game:MainGame::me:game:MainGame:static=1|local=-1|operand=-|string=-|float=-|targets=-
9:ldfld|member=field:game:MainGame::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
10:ldfld|member=field:game:GameSave::quests:game:QuestSystem:static=0|local=-1|operand=-|string=-|float=-|targets=-
11:callvirt|member=method:game:QuestSystem::InitQuestSystem`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
12:ldc.r4|member=-|local=-1|operand=-|string=-|float=3E99999A|targets=-
13:call|member=method:game:LoadingGUI::SetProgressBar`0(core:System.Single:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
14:ldc.r4|member=-|local=-1|operand=-|string=-|float=00000000|targets=-
15:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
16:ldfld|member=field:closure:first-timer::on_complete:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
17:ldftn|member=method:game:ExtentionTools::TryInvoke`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
18:newobj|member=method:game:GJTimer+VoidDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
19:call|member=method:game:GJTimer::AddTimer`0(core:System.Single:in=0:out=0:attrs=0,game:GJTimer+VoidDelegate:in=0:out=0:attrs=0)->game:GJTimer|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
20:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
21:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractSaveGame = @"body|game:PlatformSpecific::SaveGame`0(game:SaveSlotData:in=0:out=0:attrs=0,game:GameSave:in=0:out=0:attrs=0,game:PlatformSpecific+OnSaveCompleteDelegate:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|init=1|local=0:closure:save:0|local=1:game:SaveSlotData:0
0:newobj|member=method:closure:save::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
2:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
6:ldarg.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
7:stfld|member=field:closure:save::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
9:ldarg.2|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:stfld|member=field:closure:save::held:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
11:ldstr|member=-|local=-1|operand=-|string=U2F2ZUdhbWUsIHNsb3QgPSA=|float=-|targets=-
12:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
13:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
14:stloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
15:ldloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
16:brtrue.s|member=-|local=-1|operand=3|string=-|float=-|targets=19
17:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
18:br.s|member=-|local=-1|operand=6|string=-|float=-|targets=21
19:ldloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
20:callvirt|member=method:core:System.Object::ToString`0()->core:System.String|static=0|cc=33|attrs=454|local=-1|operand=-|string=-|float=-|targets=-
21:ldstr|member=-|local=-1|operand=-|string=LCBmaWxlbmFtZSA9IA==|float=-|targets=-
22:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
23:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
24:brfalse.s|member=-|local=-1|operand=13|string=-|float=-|targets=29
25:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
26:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
27:ldfld|member=field:game:SaveSlotData::filename:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
28:br.s|member=-|local=-1|operand=5|string=-|float=-|targets=30
29:ldstr|member=-|local=-1|operand=-|string=bnVsbA==|float=-|targets=-
30:call|member=method:core:System.String::Concat`0(core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0)->core:System.String|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
31:call|member=method:unity:UnityEngine.Debug::Log`0(core:System.Object:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
32:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
33:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
34:brfalse.s|member=-|local=-1|operand=18|string=-|float=-|targets=41
35:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
36:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
37:call|member=method:game:PlatformSpecific::ShowDiskAccessIndicator`0(game:PlatformSpecific+DiskOperationType:in=0:out=0:attrs=0,core:System.Boolean:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
38:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
39:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
40:callvirt|member=method:game:SaveSlotData::PrepareForSave`0()->core:System.Void|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
41:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
42:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
43:stfld|member=field:closure:save::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
44:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
45:ldftn|member=method:callback.save-allocation|closure:save::<SaveGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
46:newobj|member=method:core:System.Action::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
47:call|member=method:game:PlatformSpecific::DelayByOneFrame`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
48:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractDelay = @"body|game:PlatformSpecific::DelayByOneFrame`0(core:System.Action:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|init=1|local=0:closure:delay:0
0:newobj|member=method:closure:delay::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
1:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
2:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:stfld|member=field:closure:delay::action:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
6:ldfld|member=field:closure:delay::action:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
7:brtrue.s|member=-|local=-1|operand=1|string=-|float=-|targets=9
8:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-
9:ldc.r4|member=-|local=-1|operand=-|string=-|float=3A83126F|targets=-
10:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
11:ldftn|member=method:callback.delay-timer|closure:delay::<DelayByOneFrame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
12:newobj|member=method:game:GJTimer+VoidDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
13:call|member=method:game:GJTimer::AddTimer`0(core:System.Single:in=0:out=0:attrs=0,game:GJTimer+VoidDelegate:in=0:out=0:attrs=0)->game:GJTimer|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
14:pop|member=-|local=-1|operand=-|string=-|float=-|targets=-
15:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractAllocator = @"body|callback.save-allocation|closure:save::<SaveGame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|init=1|local=0:game:GameSave:0|local=1:game:PlatformSpecific+OnSaveCompleteDelegate:0|local=2:game:PlatformSpecific+OnSaveCompleteDelegate:0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
2:brtrue.s|member=-|local=-1|operand=60|string=-|float=-|targets=19
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:newobj|member=method:game:SaveSlotData::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
5:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
6:call|member=method:game:PlatformSpecific::GetNewSlotFilename`0()->core:System.String|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
7:stfld|member=field:game:SaveSlotData::filename:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
8:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
9:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:ldfld|member=field:closure:save::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
11:stfld|member=field:game:SaveSlotData::linked-save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
12:stfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
13:ldstr|member=-|local=-1|operand=-|string=Q3JlYXRlZCBhIG5ldyBzYXZlIGZpbGVuYW1lID0g|float=-|targets=-
14:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
15:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
16:ldfld|member=field:game:SaveSlotData::filename:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
17:call|member=method:core:System.String::Concat`0(core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0)->core:System.String|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
18:call|member=method:unity:UnityEngine.Debug::Log`0(core:System.Object:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
19:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
20:ldfld|member=field:closure:save::slot:game:SaveSlotData:static=0|local=-1|operand=-|string=-|float=-|targets=-
21:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
22:ldfld|member=field:closure:save::save:game:GameSave:static=0|local=-1|operand=-|string=-|float=-|targets=-
23:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
24:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
25:ldfld|member=field:closure:save::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
26:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
27:stloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
28:brtrue.s|member=-|local=-1|operand=22|string=-|float=-|targets=38
29:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
30:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
31:ldftn|member=method:callback.save-writer|closure:save::<SaveGame>b__1`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=131|local=-1|operand=-|string=-|float=-|targets=-
32:newobj|member=method:game:PlatformSpecific+OnSaveCompleteDelegate::.ctor`0(core:System.Object:in=0:out=0:attrs=0,core:System.IntPtr:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
33:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
34:stloc.2|member=-|local=2|operand=-|string=-|float=-|targets=-
35:stfld|member=field:closure:save::cache:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
36:ldloc.2|member=-|local=2|operand=-|string=-|float=-|targets=-
37:stloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
38:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
39:ldloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
40:call|member=method:game:PlatformSpecific::SaveSlotInfoAndData`0(game:SaveSlotData:in=0:out=0:attrs=0,game:GameSave:in=0:out=0:attrs=0,game:PlatformSpecific+OnSaveCompleteDelegate:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
41:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractDelayTimer = @"body|callback.delay-timer|closure:delay::<DelayByOneFrame>b__0`0()->core:System.Void|static=0|cc=33|attrs=131|init=0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:ldfld|member=field:closure:delay::action:core:System.Action:static=0|local=-1|operand=-|string=-|float=-|targets=-
2:callvirt|member=method:core:System.Action::Invoke`0()->core:System.Void|static=0|cc=33|attrs=454|local=-1|operand=-|string=-|float=-|targets=-
3:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractWriterComplete = @"body|callback.save-writer|closure:save::<SaveGame>b__1`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=131|init=0
0:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:ldc.i4.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
2:call|member=method:game:PlatformSpecific::ShowDiskAccessIndicator`0(game:PlatformSpecific+DiskOperationType:in=0:out=0:attrs=0,core:System.Boolean:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=145|local=-1|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:ldfld|member=field:closure:save::held:game:PlatformSpecific+OnSaveCompleteDelegate:static=0|local=-1|operand=-|string=-|float=-|targets=-
5:ldarg.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
6:callvirt|member=method:game:PlatformSpecific+OnSaveCompleteDelegate::Invoke`0(game:SaveSlotData:in=0:out=0:attrs=0)->core:System.Void|static=0|cc=33|attrs=454|local=-1|operand=-|string=-|float=-|targets=-
7:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractFilename = @"body|game:PlatformSpecific::GetNewSlotFilename`0()->core:System.String|static=1|cc=1|attrs=145|init=1|local=0:core:System.Int32:0|local=1:core:System.String:0|local=2:core:System.Boolean:0|local=3:core:System.Collections.Generic.List`1+Enumerator<game:SaveSlotData>:0
0:ldc.i4.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
2:br.s|member=-|local=-1|operand=75|string=-|float=-|targets=32
3:ldloca.s|member=-|local=0|operand=-|string=-|float=-|targets=-
4:call|member=method:core:System.Int32::ToString`0()->core:System.String|static=0|cc=33|attrs=198|local=-1|operand=-|string=-|float=-|targets=-
5:stloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
6:ldc.i4.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
7:stloc.2|member=-|local=2|operand=-|string=-|float=-|targets=-
8:ldsfld|member=field:game:PlatformSpecific::_slots:core:System.Collections.Generic.List`1<game:SaveSlotData>:static=1|local=-1|operand=-|string=-|float=-|targets=-
9:callvirt|member=method:core:System.Collections.Generic.List`1<game:SaveSlotData>::GetEnumerator`0()->core:System.Collections.Generic.List`1+Enumerator<game:SaveSlotData>|static=0|cc=33|attrs=134|local=-1|operand=-|string=-|float=-|targets=-
10:stloc.3|member=-|local=3|operand=-|string=-|float=-|targets=-
11:br.s|member=-|local=-1|operand=22|string=-|float=-|targets=20
12:ldloca.s|member=-|local=3|operand=-|string=-|float=-|targets=-
13:call|member=method:core:System.Collections.Generic.List`1+Enumerator<game:SaveSlotData>::get_Current`0()->game:SaveSlotData|static=0|cc=33|attrs=2534|local=-1|operand=-|string=-|float=-|targets=-
14:ldfld|member=field:game:SaveSlotData::filename:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
15:ldloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
16:call|member=method:core:System.String::op_Equality`0(core:System.String:in=0:out=0:attrs=0,core:System.String:in=0:out=0:attrs=0)->core:System.Boolean|static=1|cc=1|attrs=2198|local=-1|operand=-|string=-|float=-|targets=-
17:brfalse.s|member=-|local=-1|operand=2|string=-|float=-|targets=20
18:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
19:stloc.2|member=-|local=2|operand=-|string=-|float=-|targets=-
20:ldloca.s|member=-|local=3|operand=-|string=-|float=-|targets=-
21:call|member=method:core:System.Collections.Generic.List`1+Enumerator<game:SaveSlotData>::MoveNext`0()->core:System.Boolean|static=0|cc=33|attrs=486|local=-1|operand=-|string=-|float=-|targets=-
22:brtrue.s|member=-|local=-1|operand=-31|string=-|float=-|targets=12
23:leave.s|member=-|local=-1|operand=14|string=-|float=-|targets=28
24:ldloca.s|member=-|local=3|operand=-|string=-|float=-|targets=-
25:constrained.|member=type:core:System.Collections.Generic.List`1+Enumerator<game:SaveSlotData>|local=-1|operand=-|string=-|float=-|targets=-
26:callvirt|member=method:core:System.IDisposable::Dispose`0()->core:System.Void|static=0|cc=33|attrs=1478|local=-1|operand=-|string=-|float=-|targets=-
27:endfinally|member=-|local=-1|operand=-|string=-|float=-|targets=-
28:ldloc.2|member=-|local=2|operand=-|string=-|float=-|targets=-
29:brtrue.s|member=-|local=-1|operand=2|string=-|float=-|targets=32
30:ldloc.1|member=-|local=1|operand=-|string=-|float=-|targets=-
31:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-
32:ldloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
33:dup|member=-|local=-1|operand=-|string=-|float=-|targets=-
34:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
35:add|member=-|local=-1|operand=-|string=-|float=-|targets=-
36:stloc.0|member=-|local=0|operand=-|string=-|float=-|targets=-
37:ldc.i4|member=-|local=-1|operand=1000|string=-|float=-|targets=-
38:ble.s|member=-|local=-1|operand=-87|string=-|float=-|targets=3
39:ldstr|member=-|local=-1|operand=-|string=R2V0TmV3U2xvdEZpbGVuYW1lOiB0b28gbWFueSBpdGVyYXRpb25z|float=-|targets=-
40:call|member=method:unity:UnityEngine.Debug::LogError`0(core:System.Object:in=0:out=0:attrs=0)->core:System.Void|static=1|cc=1|attrs=150|local=-1|operand=-|string=-|float=-|targets=-
41:ldnull|member=-|local=-1|operand=-|string=-|float=-|targets=-
42:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-
eh|Finally|catch=-|try=11:24|handler=24:28";

        private const string NativeGraphContractSlotConstructor = @"body|game:SaveSlotData::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|init=0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:call|member=method:core:System.Object::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
2:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractGameSaveConstructor = @"body|game:GameSave::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|init=1
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:newobj|member=method:game:Item::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
2:stfld|member=field:game:GameSave::_inventory:game:Item:static=0|local=-1|operand=-|string=-|float=-|targets=-
3:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
4:newobj|member=method:game:QuestSystem::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
5:stfld|member=field:game:GameSave::quests:game:QuestSystem:static=0|local=-1|operand=-|string=-|float=-|targets=-
6:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
7:newobj|member=method:game:AchievementsSystem::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
8:stfld|member=field:game:GameSave::achievements:game:AchievementsSystem:static=0|local=-1|operand=-|string=-|float=-|targets=-
9:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
10:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
11:stfld|member=field:game:GameSave::day:core:System.Int32:static=0|local=-1|operand=-|string=-|float=-|targets=-
12:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
13:newobj|member=method:game:SerializableGameMap::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
14:stfld|member=field:game:GameSave::map:game:SerializableGameMap:static=0|local=-1|operand=-|string=-|float=-|targets=-
15:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
16:newobj|member=method:game:CraftsInventory::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
17:stfld|member=field:game:GameSave::crafts:game:CraftsInventory:static=0|local=-1|operand=-|string=-|float=-|targets=-
18:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
19:newobj|member=method:game:CraftsInventory::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
20:stfld|member=field:game:GameSave::obj_crafts:game:CraftsInventory:static=0|local=-1|operand=-|string=-|float=-|targets=-
21:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
22:newobj|member=method:game:SavedDungeonsList::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
23:stfld|member=field:game:GameSave::dungeons:game:SavedDungeonsList:static=0|local=-1|operand=-|string=-|float=-|targets=-
24:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
25:newobj|member=method:game:SavedWorkersList::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
26:stfld|member=field:game:GameSave::workers:game:SavedWorkersList:static=0|local=-1|operand=-|string=-|float=-|targets=-
27:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
28:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
29:stfld|member=field:game:GameSave::unlocked_techs:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
30:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
31:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
32:stfld|member=field:game:GameSave::unlocked_crafts:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
33:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
34:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
35:stfld|member=field:game:GameSave::locked_crafts:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
36:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
37:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
38:stfld|member=field:game:GameSave::unlocked_works:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
39:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
40:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
41:stfld|member=field:game:GameSave::unlocked_phrases:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
42:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
43:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
44:stfld|member=field:game:GameSave::unlocked_perks:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
45:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
46:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
47:stfld|member=field:game:GameSave::black_list_of_phrases:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
48:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
49:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
50:stfld|member=field:game:GameSave::completed_one_time_crafts:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
51:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
52:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
53:stfld|member=field:game:GameSave::known_world_zones:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
54:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
55:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
56:stfld|member=field:game:GameSave::known_fishes:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
57:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
58:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
59:stfld|member=field:game:GameSave::known_fishes_clear:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
60:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
61:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
62:stfld|member=field:game:GameSave::last_bait_reservoirs:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
63:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
64:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
65:stfld|member=field:game:GameSave::last_bait_baits:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
66:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
67:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
68:stfld|member=field:game:GameSave::revealed_techs:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
69:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
70:newobj|member=method:core:System.Collections.Generic.List`1<core:System.String>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
71:stfld|member=field:game:GameSave::visible_techs:core:System.Collections.Generic.List`1<core:System.String>:static=0|local=-1|operand=-|string=-|float=-|targets=-
72:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
73:newobj|member=method:core:System.Collections.Generic.List`1<core:System.Int32>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
74:stfld|member=field:game:GameSave::unlocked_tech_branches:core:System.Collections.Generic.List`1<core:System.Int32>:static=0|local=-1|operand=-|string=-|float=-|targets=-
75:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
76:newobj|member=method:game:PlayersTavernEngine::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
77:stfld|member=field:game:GameSave::players_tavern_engine:game:PlayersTavernEngine:static=0|local=-1|operand=-|string=-|float=-|targets=-
78:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
79:newobj|member=method:game:DLCRefugees.RefugeeCampData::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
80:stfld|member=field:game:GameSave::refugees_camp_data:game:DLCRefugees.RefugeeCampData:static=0|local=-1|operand=-|string=-|float=-|targets=-
81:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
82:ldc.i4.4|member=-|local=-1|operand=-|string=-|float=-|targets=-
83:newarr|member=type:core:System.String|local=-1|operand=-|string=-|float=-|targets=-
84:stfld|member=field:game:GameSave::equipped_items:core:System.String[1]:static=0|local=-1|operand=-|string=-|float=-|targets=-
85:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
86:newobj|member=method:game:GameLogics::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
87:stfld|member=field:game:GameSave::game_logics:game:GameLogics:static=0|local=-1|operand=-|string=-|float=-|targets=-
88:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
89:ldc.i4.s|member=-|local=-1|operand=100|string=-|float=-|targets=-
90:stfld|member=field:game:GameSave::max_hp:core:System.Int32:static=0|local=-1|operand=-|string=-|float=-|targets=-
91:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
92:ldc.i4.s|member=-|local=-1|operand=100|string=-|float=-|targets=-
93:stfld|member=field:game:GameSave::max_energy:core:System.Int32:static=0|local=-1|operand=-|string=-|float=-|targets=-
94:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
95:ldc.i4.s|member=-|local=-1|operand=100|string=-|float=-|targets=-
96:stfld|member=field:game:GameSave::max_sanity:core:System.Int32:static=0|local=-1|operand=-|string=-|float=-|targets=-
97:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
98:ldc.i4.1|member=-|local=-1|operand=-|string=-|float=-|targets=-
99:conv.i8|member=-|local=-1|operand=-|string=-|float=-|targets=-
100:stfld|member=field:game:GameSave::unique_id_iterator:core:System.Int64:static=0|local=-1|operand=-|string=-|float=-|targets=-
101:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
102:newobj|member=method:core:System.Collections.Generic.List`1<game:GameSave+SavedDropItem>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
103:stfld|member=field:game:GameSave::drops:core:System.Collections.Generic.List`1<game:GameSave+SavedDropItem>:static=0|local=-1|operand=-|string=-|float=-|targets=-
104:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
105:ldstr|member=-|local=-1|operand=-|string=|float=-|targets=-
106:stfld|member=field:game:GameSave::_environment_preset:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
107:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
108:ldstr|member=-|local=-1|operand=-|string=|float=-|targets=-
109:stfld|member=field:game:GameSave::_stored_environment_preset:core:System.String:static=0|local=-1|operand=-|string=-|float=-|targets=-
110:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
111:newobj|member=method:core:System.Collections.Generic.List`1<game:PlayerBuff>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
112:stfld|member=field:game:GameSave::buffs:core:System.Collections.Generic.List`1<game:PlayerBuff>:static=0|local=-1|operand=-|string=-|float=-|targets=-
113:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
114:newobj|member=method:game:KnownNPCList::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
115:stfld|member=field:game:GameSave::known_npcs:game:KnownNPCList:static=0|local=-1|operand=-|string=-|float=-|targets=-
116:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
117:newobj|member=method:core:System.Collections.Generic.List`1<game:GameSave+SavedGDPoint>::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
118:stfld|member=field:game:GameSave::gd_points:core:System.Collections.Generic.List`1<game:GameSave+SavedGDPoint>:static=0|local=-1|operand=-|string=-|float=-|targets=-
119:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
120:call|member=method:game:LazyConsts::get_VERSION`0()->core:System.Single|static=1|cc=1|attrs=2198|local=-1|operand=-|string=-|float=-|targets=-
121:stfld|member=field:game:GameSave::game_version:core:System.Single:static=0|local=-1|operand=-|string=-|float=-|targets=-
122:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
123:call|member=method:game:LazyConsts::get_VERSION`0()->core:System.Single|static=1|cc=1|attrs=2198|local=-1|operand=-|string=-|float=-|targets=-
124:stfld|member=field:game:GameSave::max_version:core:System.Single:static=0|local=-1|operand=-|string=-|float=-|targets=-
125:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
126:call|member=method:core:System.Object::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
127:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractInitialClosureConstructor = @"body|closure:initial::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|init=0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:call|member=method:core:System.Object::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
2:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractFirstTimerClosureConstructor = @"body|closure:first-timer::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|init=0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:call|member=method:core:System.Object::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
2:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractSaveClosureConstructor = @"body|closure:save::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|init=0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:call|member=method:core:System.Object::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
2:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        private const string NativeGraphContractDelayClosureConstructor = @"body|closure:delay::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|init=0
0:ldarg.0|member=-|local=-1|operand=-|string=-|float=-|targets=-
1:call|member=method:core:System.Object::.ctor`0()->core:System.Void|static=0|cc=33|attrs=6278|local=-1|operand=-|string=-|float=-|targets=-
2:ret|member=-|local=-1|operand=-|string=-|float=-|targets=-";

        // This diagnostic representation is also the input to the finite
        // versioned body contracts below. Branches are stored as instruction
        // indexes rather than byte offsets so the contract names the edge,
        // not an encoding detail. The representation records every opcode,
        // operand, local, member reference, and exception boundary.
        internal static string DescribeNativeGraphBodyContract(MethodBase method,
            NativeShapes bootstrap, NativePayloadShapes payload)
        {
            if (method == null || bootstrap == null || payload == null ||
                !TryReadMemberInstructions(method, out List<MemberInstruction> body))
                return null;
            MethodBody methodBody;
            try { methodBody = method.GetMethodBody(); }
            catch (Exception) { return null; }
            if (methodBody == null) return null;

            string canonicalMethod = CanonicalGraphMethod(method, bootstrap, payload);
            if (canonicalMethod == null) return null;

            var result = new StringBuilder();
            result.Append("body|").Append(canonicalMethod)
                .Append("|init=").Append(methodBody.InitLocals ? "1" : "0");
            foreach (LocalVariableInfo local in methodBody.LocalVariables)
                result.Append("|local=").Append(local.LocalIndex.ToString(
                    CultureInfo.InvariantCulture)).Append(":")
                    .Append(CanonicalGraphType(local.LocalType, bootstrap, payload))
                    .Append(":").Append(local.IsPinned ? "1" : "0");

            var offsetToIndex = body.Select((instruction, index) => new
                { instruction.InstructionOffset, Index = index })
                .ToDictionary(row => row.InstructionOffset, row => row.Index);
            for (int index = 0; index < body.Count; index++)
            {
                MemberInstruction instruction = body[index];
                string canonicalMember = instruction.Member == null ? "-" :
                    CanonicalGraphMember(instruction.Member, bootstrap, payload);
                if (canonicalMember == null) return null;
                result.Append("\n").Append(index.ToString(CultureInfo.InvariantCulture))
                    .Append(":").Append(instruction.OpCode.Name)
                    .Append("|member=").Append(canonicalMember)
                    .Append("|local=").Append(instruction.LocalIndex.ToString(
                        CultureInfo.InvariantCulture))
                    .Append("|operand=").Append(CanonicalGraphOperand(
                        instruction.Operand))
                    .Append("|string=").Append(instruction.StringLiteral == null ? "-" :
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(
                            instruction.StringLiteral)))
                    .Append("|float=").Append(instruction.FloatLiteral.HasValue ?
                        BitConverter.ToInt32(BitConverter.GetBytes(
                            instruction.FloatLiteral.Value), 0).ToString("X8",
                                CultureInfo.InvariantCulture) : "-")
                    .Append("|targets=");
                if (instruction.BranchTargets.Length == 0)
                    result.Append("-");
                else
                {
                    for (int targetIndex = 0;
                        targetIndex < instruction.BranchTargets.Length; targetIndex++)
                    {
                        if (targetIndex != 0) result.Append(",");
                        int target = instruction.BranchTargets[targetIndex];
                        result.Append(target == methodBody.GetILAsByteArray().Length ?
                            body.Count.ToString(CultureInfo.InvariantCulture) :
                            offsetToIndex.TryGetValue(target, out int mapped) ?
                                mapped.ToString(CultureInfo.InvariantCulture) : "?");
                    }
                }
            }

            byte[] bytes = methodBody.GetILAsByteArray();
            foreach (ExceptionHandlingClause clause in
                methodBody.ExceptionHandlingClauses.Cast<ExceptionHandlingClause>())
            {
                result.Append("\neh|").Append(clause.Flags.ToString())
                    .Append("|catch=").Append(clause.Flags !=
                        ExceptionHandlingClauseOptions.Clause ? "-" :
                        CanonicalGraphType(clause.CatchType, bootstrap, payload))
                    .Append("|try=").Append(GraphBoundaryIndex(clause.TryOffset,
                        bytes.Length, body, offsetToIndex)).Append(":")
                    .Append(GraphBoundaryIndex(clause.TryOffset + clause.TryLength,
                        bytes.Length, body, offsetToIndex))
                    .Append("|handler=").Append(GraphBoundaryIndex(
                        clause.HandlerOffset, bytes.Length, body, offsetToIndex))
                    .Append(":").Append(GraphBoundaryIndex(
                        clause.HandlerOffset + clause.HandlerLength, bytes.Length,
                        body, offsetToIndex));
            }
            return result.ToString();
        }

        private static bool HasExactVersionedNativeGraphContracts(
            NativeShapes bootstrap, NativePayloadShapes payload,
            out NativeBootstrapNativeConstructionGraph constructionGraph,
            out string error)
        {
            constructionGraph = null;
            error = "the versioned native graph contract is unavailable";
            if (bootstrap == null || payload == null) return false;
            if (!GraveyardKeeperCoop.Multiplayer.NativeBootstrapNativeConstructionContracts
                    .TryValidate(typeof(GameSave).Assembly, out constructionGraph,
                        out error))
                return false;
            if (constructionGraph == null ||
                constructionGraph.ExecutableNativeMethods.Count != 21 ||
                constructionGraph.TrustedEngineMethods.Count != 2 ||
                constructionGraph.TypesWithoutTypeInitializer.Count != 13 ||
                constructionGraph.PresentNativeTypeInitializers.Count != 2)
            {
                constructionGraph = null;
                error = "the reviewed native constructor closure has an unexpected finite role count";
                return false;
            }
            return HasExactVersionedNativePayloadContracts(bootstrap, payload,
                allowH1CompilerForms: false, out error);
        }

        private static bool HasExactVersionedNativeH1Contracts(
            NativeShapes bootstrap, NativePayloadShapes payload,
            out NativeBootstrapH1ConstructionBackingEvidence constructionBacking,
            out string error)
        {
            constructionBacking = null;
            error = "the versioned H1 native graph contract is unavailable";
            if (bootstrap == null || payload == null) return false;
            if (!TryValidateNativeH1Backing(
                    typeof(GameSave).Assembly, out constructionBacking, out error))
                return false;
            if (constructionBacking == null ||
                constructionBacking.RawBackingMethods.Count != 21 ||
                constructionBacking.TrustedEngineMethods.Count != 2 ||
                constructionBacking.TypesWithoutTypeInitializer.Count != 13 ||
                constructionBacking.PresentNativeTypeInitializers.Count != 2)
            {
                constructionBacking = null;
                error = "the reviewed H1 native construction backing surface has an unexpected finite role count";
                return false;
            }
            if (!HasExactVersionedNativePayloadContracts(bootstrap, payload,
                    allowH1CompilerForms: true, out error))
            {
                constructionBacking = null;
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool HasExactVersionedNativePayloadContracts(
            NativeShapes bootstrap, NativePayloadShapes payload,
            bool allowH1CompilerForms,
            out string error)
        {
            error = "the versioned native payload graph contract is unavailable";
            if (bootstrap == null || payload == null) return false;
            FieldInfo[] firstTimerFields = GetDeclaredInstanceFields(
                bootstrap.FirstTimerCallback?.DeclaringType);
            if (!HasExactDeclaredInstanceFieldSet(
                    bootstrap.OnNewGameCompletion?.DeclaringType,
                    bootstrap.OnNewGameLoadedDelegate,
                    bootstrap.OnNewGameCachedCompletion) ||
                firstTimerFields.Length != 1 ||
                firstTimerFields[0].FieldType != typeof(Action) ||
                !HasExactDeclaredInstanceFieldSet(
                    payload.SaveGameDelayedAction?.DeclaringType,
                    payload.SaveGameDelayedSlotField,
                    payload.SaveGameDelayedSaveField,
                    payload.SaveGameDelayedOriginalCallbackField,
                    payload.SaveGameDelayedCachedCompletionField) ||
                !HasExactDeclaredInstanceFieldSet(
                    payload.DelayTimerCallback?.DeclaringType,
                    payload.DelayTimerActionField))
            {
                error = "the versioned native graph closure field inventory changed";
                return false;
            }
            ConstructorInfo slotConstructor = typeof(SaveSlotData).GetConstructor(
                NativeMembers, null, Type.EmptyTypes, null);
            ConstructorInfo saveConstructor = typeof(GameSave).GetConstructor(
                NativeMembers, null, Type.EmptyTypes, null);
            ConstructorInfo initialClosureConstructor = GetExactConstructor(
                bootstrap.OnNewGameCompletion?.DeclaringType, Type.EmptyTypes);
            ConstructorInfo firstTimerClosureConstructor = GetExactConstructor(
                bootstrap.FirstTimerCallback?.DeclaringType, Type.EmptyTypes);
            ConstructorInfo saveClosureConstructor = GetExactConstructor(
                payload.SaveGameDelayedAction?.DeclaringType, Type.EmptyTypes);
            ConstructorInfo delayClosureConstructor = GetExactConstructor(
                payload.DelayTimerCallback?.DeclaringType, Type.EmptyTypes);

            MethodBase[] methods =
            {
                bootstrap.OnNewGame,
                bootstrap.CreateNewSave,
                bootstrap.OnNewGameCompletion,
                bootstrap.OnSaveComplete,
                bootstrap.FirstTimerCallback,
                payload.SaveGame,
                payload.DelayByOneFrame,
                payload.SaveGameDelayedAction,
                payload.DelayTimerCallback,
                payload.SaveGameWriterCompletion,
                payload.GetNewSlotFilename,
                slotConstructor,
                saveConstructor,
                initialClosureConstructor,
                firstTimerClosureConstructor,
                saveClosureConstructor,
                delayClosureConstructor
            };
            string[] contracts =
            {
                NativeGraphContractOnNewGame,
                NativeGraphContractCreateNewSave,
                NativeGraphContractInitialAction,
                NativeGraphContractInitialSaveComplete,
                NativeGraphContractFirstTimer,
                NativeGraphContractSaveGame,
                NativeGraphContractDelay,
                NativeGraphContractAllocator,
                NativeGraphContractDelayTimer,
                NativeGraphContractWriterComplete,
                NativeGraphContractFilename,
                NativeGraphContractSlotConstructor,
                NativeGraphContractGameSaveConstructor,
                NativeGraphContractInitialClosureConstructor,
                NativeGraphContractFirstTimerClosureConstructor,
                NativeGraphContractSaveClosureConstructor,
                NativeGraphContractDelayClosureConstructor
            };
            string[] roles =
            {
                "OnNewGame", "CreateNewSave", "initial Action",
                "initial save completion", "first timer", "SaveGame",
                "DelayByOneFrame", "allocator", "delay timer",
                "writer completion", "slot filename", "SaveSlotData constructor",
                "GameSave constructor", "initial closure constructor",
                "first-timer closure constructor", "save closure constructor",
                "delay closure constructor"
            };
            if (methods.Length != contracts.Length || methods.Length != roles.Length)
            {
                error = "the versioned graph contract table is inconsistent";
                return false;
            }

            for (int index = 0; index < methods.Length; index++)
            {
                string actual = DescribeNativeGraphBodyContract(methods[index],
                    bootstrap, payload);
                string installedH1Contract = allowH1CompilerForms
                    ? GetInstalledH1CompilerContract(index) : null;
                bool installedFilenameMatch = allowH1CompilerForms &&
                    index == 10 && MatchesInstalledH1FilenameContract(
                        methods[index] as MethodInfo);
                if (!IsNativeGraphBodyContractAccepted(actual,
                        contracts[index], installedH1Contract,
                        allowH1CompilerForms, installedFilenameMatch))
                {
                    error = "native graph profile " +
                        NativePayloadGraphContractVersion + " rejected " +
                        roles[index] + ": " + DescribeContractDifference(
                            contracts[index], actual);
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        internal static bool IsNativeGraphBodyContractAccepted(string actual,
            string fixtureContract, string installedH1Contract,
            bool allowH1CompilerForms, bool installedFilenameMatch)
        {
            if (actual == null) return false;
            return string.Equals(actual, fixtureContract,
                    StringComparison.Ordinal) ||
                (allowH1CompilerForms && installedH1Contract != null &&
                 string.Equals(actual, installedH1Contract,
                    StringComparison.Ordinal)) ||
                (allowH1CompilerForms && installedFilenameMatch);
        }

        private static string GetInstalledH1CompilerContract(int roleIndex)
        {
            switch (roleIndex)
            {
                case 0: return NativeH1CompilerContractOnNewGame;
                case 1: return NativeH1CompilerContractCreateNewSave;
                case 2: return NativeH1CompilerContractInitialAction;
                case 3: return NativeH1CompilerContractInitialSaveComplete;
                case 4: return NativeH1CompilerContractFirstTimer;
                case 5: return NativeH1CompilerContractSaveGame;
                case 6: return NativeH1CompilerContractDelayByOneFrame;
                case 7: return NativeH1CompilerContractAllocator;
                case 12: return BuildNativeH1GameSaveConstructorContract();
                default: return null;
            }
        }

        private static bool MatchesInstalledH1FilenameContract(
            MethodInfo filename)
        {
            MethodInfo debugLogError = typeof(UnityEngine.Debug).GetMethod(
                "LogError", NativeMembers, null, new[] { typeof(object) }, null);
            return filename != null && debugLogError != null &&
                TryReadMemberInstructions(filename,
                    out List<MemberInstruction> body) &&
                HasExactInstalledFilenameBranches(filename, body,
                    debugLogError, out _);
        }

        // This is the fixed installed-compiler variant of the retained native
        // GameSave constructor descriptor: the installed image inserts one
        // conv.r4 after each exact LazyConsts.VERSION getter. Build the
        // expected text from the immutable fixture descriptor, not from
        // inspected image bytes, and refuse if that reviewed base drifts.
        private static string BuildNativeH1GameSaveConstructorContract()
        {
            string[] expected = NativeGraphContractGameSaveConstructor.Split('\n');
            var result = new List<string>(expected.Length + 2);
            int indexShift = 0;
            int conversionCount = 0;
            foreach (string line in expected)
            {
                int colon = line.IndexOf(':');
                int index = -1;
                bool instruction = colon > 0 && int.TryParse(
                    line.Substring(0, colon), out index);
                string adjusted = instruction
                    ? (index + indexShift).ToString() + line.Substring(colon)
                    : line;
                result.Add(adjusted);
                if (adjusted.IndexOf(
                        "call|member=method:game:LazyConsts::get_VERSION`0(",
                        StringComparison.Ordinal) < 0)
                    continue;
                conversionCount++;
                indexShift++;
                result.Add((index + indexShift).ToString() +
                    ":conv.r4|member=-|local=-1|operand=-|string=-|float=-|targets=-");
            }
            return conversionCount == 2 ? string.Join("\n", result) : null;
        }

        private static FieldInfo[] GetDeclaredInstanceFields(Type type)
        {
            if (type == null) return Array.Empty<FieldInfo>();
            return type.GetFields(BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(field => !field.IsStatic).ToArray();
        }

        private static bool HasExactDeclaredInstanceFieldSet(Type declaringType,
            params FieldInfo[] expected)
        {
            FieldInfo[] actual = GetDeclaredInstanceFields(declaringType);
            return expected != null && actual.Length == expected.Length &&
                expected.All(field => field != null && !field.IsStatic &&
                    field.DeclaringType == declaringType && actual.Contains(field)) &&
                actual.All(field => expected.Contains(field));
        }

        private static string DescribeContractDifference(string expected,
            string actual)
        {
            if (actual == null) return "body decoding or metadata inspection failed";
            string[] expectedLines = expected.Split('\n');
            string[] actualLines = actual.Split('\n');
            int limit = Math.Min(expectedLines.Length, actualLines.Length);
            for (int index = 0; index < limit; index++)
                if (!string.Equals(expectedLines[index], actualLines[index],
                        StringComparison.Ordinal))
                    return "instruction contract differs at line " +
                        index.ToString(CultureInfo.InvariantCulture);
            return "instruction contract length differs (expected " +
                expectedLines.Length.ToString(CultureInfo.InvariantCulture) +
                " lines, actual " + actualLines.Length.ToString(
                    CultureInfo.InvariantCulture) + ")";
        }

        private static string CanonicalGraphOperand(object operand)
        {
            if (operand == null) return "-";
            if (operand is IFormattable formattable)
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            return operand.ToString();
        }

        private static string GraphBoundaryIndex(int offset, int bodyLength,
            IList<MemberInstruction> body, IDictionary<int, int> offsetToIndex)
        {
            if (offset == bodyLength) return body.Count.ToString(
                CultureInfo.InvariantCulture);
            return offsetToIndex.TryGetValue(offset, out int index) ?
                index.ToString(CultureInfo.InvariantCulture) : "?";
        }

        private static string CanonicalGraphMethod(MethodBase method,
            NativeShapes bootstrap, NativePayloadShapes payload)
        {
            if (method == null) return null;
            ParameterInfo[] parameters;
            try { parameters = method.GetParameters(); }
            catch (Exception) { return null; }
            if (parameters == null || parameters.Any(parameter =>
                    !HasNoGraphCustomModifiers(parameter)))
                return null;
            string role = NativeGraphMethodRole(method, bootstrap, payload);
            string name = method is ConstructorInfo ? ".ctor" : method.Name;
            MethodInfo info = method as MethodInfo;
            if (info != null)
            {
                try
                {
                    if (!HasNoGraphCustomModifiers(info.ReturnParameter))
                        return null;
                }
                catch (Exception) { return null; }
            }
            int genericArity = info != null && info.IsGenericMethod
                ? info.GetGenericArguments().Length : 0;
            string genericArguments = info != null && info.IsGenericMethod
                ? "<" + string.Join(",", info.GetGenericArguments().Select(argument =>
                    CanonicalGraphType(argument, bootstrap, payload))) + ">" : "";
            string signature = (role == null ? "" : role + "|") +
                CanonicalGraphType(method.DeclaringType, bootstrap, payload) +
                "::" + name + "`" + genericArity.ToString(
                    CultureInfo.InvariantCulture) + genericArguments + "(" +
                string.Join(",", parameters.Select(parameter =>
                    CanonicalGraphType(parameter.ParameterType, bootstrap, payload) +
                    ":in=" + (parameter.IsIn ? "1" : "0") +
                    ":out=" + (parameter.IsOut ? "1" : "0") +
                    ":attrs=" + ((int)parameter.Attributes).ToString(
                        CultureInfo.InvariantCulture))) + ")->" +
                (info == null ? "core:System.Void" : CanonicalGraphType(
                    info.ReturnType, bootstrap, payload)) +
                "|static=" + (method.IsStatic ? "1" : "0") +
                "|cc=" + ((int)method.CallingConvention).ToString(
                    CultureInfo.InvariantCulture) +
                "|attrs=" + ((int)method.Attributes).ToString(
                    CultureInfo.InvariantCulture);
            return signature;
        }

        private static bool HasNoGraphCustomModifiers(ParameterInfo parameter)
        {
            if (parameter == null) return false;
            try
            {
                Type[] required = parameter.GetRequiredCustomModifiers();
                Type[] optional = parameter.GetOptionalCustomModifiers();
                return required != null && required.Length == 0 &&
                    optional != null && optional.Length == 0;
            }
            catch (Exception) { return false; }
        }

        private static string NativeGraphMethodRole(MethodBase method,
            NativeShapes bootstrap, NativePayloadShapes payload)
        {
            if (SameExactGraphMethodIdentity(method,
                    bootstrap.OnNewGameCompletion)) return "callback.initial-action";
            if (SameExactGraphMethodIdentity(method,
                    bootstrap.OnSaveComplete)) return "callback.initial-save-complete";
            if (SameExactGraphMethodIdentity(method,
                    bootstrap.FirstTimerCallback)) return "callback.first-timer";
            if (SameExactGraphMethodIdentity(method,
                    payload.SaveGameDelayedAction)) return "callback.save-allocation";
            if (SameExactGraphMethodIdentity(method,
                    payload.DelayTimerCallback)) return "callback.delay-timer";
            if (SameExactGraphMethodIdentity(method,
                    payload.SaveGameWriterCompletion)) return "callback.save-writer";
            return null;
        }

        // MethodBase.Equals is the fast path for normal runtime reflection
        // objects. Some runtimes expose identity-preserving forwarding
        // MethodInfo wrappers, so retain their role only when the module,
        // metadata token, declaring Type identity, and constructed generic
        // arguments all match exactly. This is still a metadata identity check;
        // names/signatures alone never establish a graph role.
        private static bool SameExactGraphMethodIdentity(MethodBase actual,
            MethodBase expected)
        {
            if (actual == null || expected == null) return false;
            if (Equals(actual, expected)) return true;
            try
            {
                if (actual.MemberType != expected.MemberType ||
                    !ReferenceEquals(actual.Module, expected.Module) ||
                    actual.MetadataToken != expected.MetadataToken ||
                    !ReferenceEquals(actual.DeclaringType,
                        expected.DeclaringType))
                    return false;

                MethodInfo actualMethod = actual as MethodInfo;
                MethodInfo expectedMethod = expected as MethodInfo;
                if (actualMethod == null || expectedMethod == null)
                    return actualMethod == null && expectedMethod == null;
                if (actualMethod.IsGenericMethod !=
                    expectedMethod.IsGenericMethod)
                    return false;
                if (!actualMethod.IsGenericMethod) return true;
                Type[] actualArguments = actualMethod.GetGenericArguments();
                Type[] expectedArguments = expectedMethod.GetGenericArguments();
                return actualArguments != null && expectedArguments != null &&
                    actualArguments.SequenceEqual(expectedArguments);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string CanonicalGraphMember(MemberInfo member,
            NativeShapes bootstrap, NativePayloadShapes payload)
        {
            if (member is FieldInfo field)
            {
                try
                {
                    Type[] required = field.GetRequiredCustomModifiers();
                    Type[] optional = field.GetOptionalCustomModifiers();
                    if (required == null || required.Length != 0 ||
                        optional == null || optional.Length != 0)
                        return null;
                }
                catch (Exception) { return null; }
                string role = NativeGraphFieldRole(field, bootstrap, payload);
                return "field:" + CanonicalGraphType(field.DeclaringType,
                    bootstrap, payload) + "::" + (role ?? field.Name) + ":" +
                    CanonicalGraphType(field.FieldType, bootstrap, payload) +
                    ":static=" + (field.IsStatic ? "1" : "0");
            }
            if (member is MethodBase method)
            {
                string canonicalMethod = CanonicalGraphMethod(method, bootstrap, payload);
                return canonicalMethod == null ? null : "method:" + canonicalMethod;
            }
            if (member is Type type)
                return "type:" + CanonicalGraphType(type, bootstrap, payload);
            return member.MemberType + ":" + member.Name;
        }

        private static string NativeGraphFieldRole(FieldInfo field,
            NativeShapes bootstrap, NativePayloadShapes payload)
        {
            if (Equals(field, bootstrap.OnNewGameLoadedDelegate)) return "loaded";
            if (Equals(field, bootstrap.OnNewGameCachedCompletion)) return "cache";
            if (Equals(field, payload.SaveGameDelayedSlotField)) return "slot";
            if (Equals(field, payload.SaveGameDelayedSaveField)) return "save";
            if (Equals(field, payload.SaveGameDelayedOriginalCallbackField)) return "held";
            if (Equals(field, payload.SaveGameDelayedCachedCompletionField)) return "cache";
            if (Equals(field, payload.DelayTimerActionField)) return "action";
            if (Equals(field, payload.SlotFilenameField)) return "filename";
            if (Equals(field, payload.SlotLinkedSaveField)) return "linked-save";
            return null;
        }

        private static string CanonicalGraphType(Type type, NativeShapes bootstrap,
            NativePayloadShapes payload)
        {
            if (type == null) return "-";
            if (type.IsGenericParameter)
                return (type.DeclaringMethod == null ? "!" : "!!") +
                    type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
            if (type == bootstrap.OnNewGameCompletion.DeclaringType) return "closure:initial";
            if (type == bootstrap.FirstTimerCallback.DeclaringType) return "closure:first-timer";
            if (type == payload.SaveGameDelayedAction.DeclaringType) return "closure:save";
            if (type == payload.DelayTimerCallback.DeclaringType) return "closure:delay";
            if (type.IsByRef) return CanonicalGraphType(type.GetElementType(),
                bootstrap, payload) + "&";
            if (type.IsArray) return CanonicalGraphType(type.GetElementType(),
                bootstrap, payload) + "[" + type.GetArrayRank().ToString(
                    CultureInfo.InvariantCulture) + "]";
            if (type.IsPointer) return CanonicalGraphType(type.GetElementType(),
                bootstrap, payload) + "*";
            if (type == typeof(void)) return "core:System.Void";
            if (type == typeof(object)) return "core:System.Object";
            if (type == typeof(string)) return "core:System.String";
            if (type == typeof(bool)) return "core:System.Boolean";
            if (type == typeof(byte)) return "core:System.Byte";
            if (type == typeof(short)) return "core:System.Int16";
            if (type == typeof(int)) return "core:System.Int32";
            if (type == typeof(long)) return "core:System.Int64";
            if (type == typeof(float)) return "core:System.Single";
            if (type == typeof(double)) return "core:System.Double";
            if (type == typeof(IntPtr)) return "core:System.IntPtr";
            if (type == typeof(IDisposable)) return "core:System.IDisposable";
            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                string definitionName = CanonicalGraphNamedType(definition);
                return definitionName + "<" + string.Join(",",
                    type.GetGenericArguments().Select(argument =>
                        CanonicalGraphType(argument, bootstrap, payload))) + ">";
            }
            return CanonicalGraphNamedType(type);
        }

        private static string CanonicalGraphNamedType(Type type)
        {
            if (type == typeof(UnityEngine.Vector2)) return "unity:UnityEngine.Vector2";
            if (type == typeof(UnityEngine.Vector3)) return "unity:UnityEngine.Vector3";
            if (type == typeof(UnityEngine.Debug)) return "unity:UnityEngine.Debug";
            if (type == typeof(UnityEngine.Random)) return "unity:UnityEngine.Random";
            Assembly assembly = type.Assembly;
            if (assembly == typeof(GameSave).Assembly)
                return "game:" + (type.FullName ?? type.Name);
            if (assembly == typeof(object).Assembly)
                return "core:" + (type.FullName ?? type.Name);
            if (assembly == typeof(UnityEngine.Vector3).Assembly)
                return "unity:" + (type.FullName ?? type.Name);
            return "untrusted[" +
                (assembly.FullName ?? assembly.GetName().Name) + "]:" +
                (type.FullName ?? type.Name);
        }

        internal static bool IsExactNativePayloadAction(
            NativePayloadShapes shapes, Action candidate,
            GJCommons.VoidDelegate expectedLoaded, out string error)
        {
            error = "the original OnNewGame Action is not the exact validated callback";
            if (shapes == null || candidate == null || expectedLoaded == null ||
                candidate.GetInvocationList().Length != 1 ||
                !candidate.Method.Equals(shapes.Bootstrap.OnNewGameCompletion) ||
                candidate.Target == null ||
                candidate.Target.GetType() !=
                    shapes.Bootstrap.OnNewGameCompletion.DeclaringType ||
                shapes.Bootstrap.OnNewGameLoadedDelegate == null)
                return false;
            try
            {
                if (!ReferenceEquals(shapes.Bootstrap.OnNewGameLoadedDelegate.GetValue(
                        candidate.Target), expectedLoaded))
                    return false;
                if (shapes.Bootstrap.OnNewGameCachedCompletion == null ||
                    shapes.Bootstrap.OnNewGameCachedCompletion.FieldType !=
                        typeof(PlatformSpecific.OnSaveCompleteDelegate) ||
                    shapes.Bootstrap.OnNewGameCachedCompletion.IsStatic ||
                    shapes.Bootstrap.OnNewGameCachedCompletion.DeclaringType !=
                        candidate.Target.GetType() ||
                    shapes.Bootstrap.OnNewGameCachedCompletion.GetValue(
                        candidate.Target) != null)
                    return false;
                error = string.Empty;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryResolveNativePayloadShapes(
            out NativePayloadShapes payload, out string error)
        {
            payload = null;
            if (!TryDiscoverNativePayloadShapes(out NativePayloadShapes candidate,
                    out error))
                return false;
            if (!HasExactVersionedNativeGraphContracts(candidate.Bootstrap,
                    candidate, out NativeBootstrapNativeConstructionGraph graph,
                    out error))
                return false;
            candidate.ConstructionGraph = graph;
            payload = candidate;
            error = string.Empty;
            return true;
        }

        internal static bool TryResolveNativePayloadH1Shapes(
            out NativePayloadShapes payload, out string error)
        {
            payload = null;
            if (!TryDiscoverNativePayloadShapes(out NativePayloadShapes candidate,
                    out error))
                return false;
            if (!HasExactVersionedNativeH1Contracts(candidate.Bootstrap,
                    candidate,
                    out NativeBootstrapH1ConstructionBackingEvidence backing,
                    out error))
                return false;
            candidate.H1ConstructionBacking = backing;
            payload = candidate;
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Passively discovers the exact native payload methods for Harmony
        /// TargetMethods enumeration. This deliberately stops before either
        /// legacy construction-graph or H1 backing admission, and creates no
        /// admission receipt or cache entry.
        /// </summary>
        internal static bool TryDiscoverNativePayloadPatchTargets(
            out NativePayloadShapes payload, out string error) =>
            TryDiscoverNativePayloadShapes(out payload, out error);

        /// <summary>
        /// Passive shape discovery used by both legacy strict admission and
        /// H1-specific admission. It deliberately performs no installed-patch
        /// checks so Harmony can discover targets before PatchAll.
        /// </summary>
        private static bool TryDiscoverNativePayloadShapes(
            out NativePayloadShapes payload, out string error)
        {
            payload = null;
            error = "the exact native null-slot payload callback graph is unavailable";
            if (!TryResolveSupportedShapes(out NativeShapes bootstrap,
                    out string bootstrapError))
            {
                error = bootstrapError;
                return false;
            }

            if (!NativeBootstrapEncodeShapeAdmission.TryInspectSupportedNativeMethods(
                    out NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                        encodeShapeEvidence, out string encodeShapeError))
            {
                error = "native initial GameSave encode/preparation shape is unsupported: " +
                    encodeShapeError;
                return false;
            }

            try
            {
                MethodInfo saveGame = bootstrap.SaveGame;
                MethodInfo delay = typeof(PlatformSpecific).GetMethod(
                    "DelayByOneFrame", NativeMembers, null,
                    new[] { typeof(Action) }, null);
                MethodInfo addTimer = typeof(GJTimer).GetMethod("AddTimer",
                    NativeMembers, null,
                    new[] { typeof(float), typeof(GJTimer.VoidDelegate) }, null);
                MethodInfo filename = typeof(PlatformSpecific).GetMethod(
                    "GetNewSlotFilename", NativeMembers, null, Type.EmptyTypes, null);
                MethodInfo slotWriter = typeof(PlatformSpecific).GetMethod(
                    "SaveSlotInfoAndData", NativeMembers, null,
                    new[] { typeof(SaveSlotData), typeof(GameSave),
                        typeof(PlatformSpecific.OnSaveCompleteDelegate) }, null);
                MethodInfo debugLog = typeof(UnityEngine.Debug).GetMethod(
                    "Log", NativeMembers, null, new[] { typeof(object) }, null);
                MethodInfo debugLogError = typeof(UnityEngine.Debug).GetMethod(
                    "LogError", NativeMembers, null, new[] { typeof(object) }, null);
                FieldInfo introField = typeof(Intro).GetField(
                    "need_show_first_intro", NativeMembers);
                FieldInfo slotFilename = typeof(SaveSlotData).GetField(
                    "filename_no_extension", NativeMembers);
                FieldInfo slotSave = typeof(SaveSlotData).GetField(
                    "linked_save", NativeMembers);
                MethodInfo addTimerTarget = typeof(GJTimer.VoidDelegate).GetMethod(
                    "Invoke", NativeMembers);
                MethodInfo actionInvoke = typeof(Action).GetMethod("Invoke", NativeMembers);
                MethodInfo completionInvoke = typeof(
                    PlatformSpecific.OnSaveCompleteDelegate).GetMethod("Invoke",
                    NativeMembers);
                Type diskOperationType = typeof(PlatformSpecific).GetNestedType(
                    "DiskOperationType", NativeMembers);
                MethodInfo hideDisk = diskOperationType == null ? null :
                    typeof(PlatformSpecific).GetMethod(
                        "ShowDiskAccessIndicator", NativeMembers, null,
                        new[] { diskOperationType, typeof(bool) }, null);

                if (!IsMethod(delay, typeof(PlatformSpecific), "DelayByOneFrame",
                        typeof(void), true, new[] { typeof(Action) }) ||
                    !IsMethod(addTimer, typeof(GJTimer), "AddTimer", typeof(GJTimer),
                        true, new[] { typeof(float), typeof(GJTimer.VoidDelegate) }) ||
                    !IsMethod(filename, typeof(PlatformSpecific), "GetNewSlotFilename",
                        typeof(string), true, Type.EmptyTypes) ||
                    !filename.IsPrivate ||
                    !IsMethod(slotWriter, typeof(PlatformSpecific), "SaveSlotInfoAndData",
                        typeof(void), true, new[] { typeof(SaveSlotData), typeof(GameSave),
                            typeof(PlatformSpecific.OnSaveCompleteDelegate) }) ||
                    !slotWriter.IsPrivate ||
                    !IsMethod(debugLog, typeof(UnityEngine.Debug), "Log", typeof(void),
                        true, new[] { typeof(object) }) ||
                    !IsMethod(debugLogError, typeof(UnityEngine.Debug), "LogError",
                        typeof(void), true, new[] { typeof(object) }) ||
                    introField?.FieldType != typeof(bool) || !introField.IsStatic ||
                    slotFilename?.FieldType != typeof(string) || slotFilename.IsStatic ||
                    slotSave?.FieldType != typeof(GameSave) || slotSave.IsStatic ||
                    !IsMethod(actionInvoke, typeof(Action), "Invoke", typeof(void),
                        false, Type.EmptyTypes) ||
                    !IsMethod(completionInvoke,
                        typeof(PlatformSpecific.OnSaveCompleteDelegate), "Invoke",
                        typeof(void), false, new[] { typeof(SaveSlotData) }) ||
                    diskOperationType == null || !diskOperationType.IsEnum ||
                    !diskOperationType.IsNestedPrivate ||
                    !IsMethod(hideDisk, typeof(PlatformSpecific), "ShowDiskAccessIndicator",
                        typeof(void), true, new[] { diskOperationType, typeof(bool) }) ||
                    !hideDisk.IsPrivate)
                {
                    error = "one or more native SaveGame, timer, slot, or deferred-store signatures changed";
                    return false;
                }

                if (!TryReadMemberInstructions(bootstrap.OnNewGameCompletion,
                        out var initialAction) ||
                    CountFieldStores(initialAction, bootstrap.MainGamePlayer) != 1 ||
                    CountStaticFieldStores(initialAction, introField) != 1 ||
                    CountCalls(initialAction, saveGame) != 1 ||
                    !(FindUniqueFieldStore(initialAction, bootstrap.MainGamePlayer) <
                      FindUniqueStaticFieldStore(initialAction, introField) &&
                      FindUniqueStaticFieldStore(initialAction, introField) <
                      FindUniqueCall(initialAction, saveGame)))
                {
                    error = "the original OnNewGame Action no longer has one ordered player/Intro store pair before its null-slot SaveGame call (method=" + bootstrap.OnNewGameCompletion +
                        ", playerStores=" + (TryReadMemberInstructions(bootstrap.OnNewGameCompletion, out var diagnosticInstructions) ? CountFieldStores(diagnosticInstructions, bootstrap.MainGamePlayer).ToString() : "unreadable") +
                        ", introStores=" + (diagnosticInstructions == null ? "unreadable" : CountStaticFieldStores(diagnosticInstructions, introField).ToString()) +
                        ", saveCalls=" + (diagnosticInstructions == null ? "unreadable" : CountCalls(diagnosticInstructions, saveGame).ToString()) +
                        ", stores=" + (diagnosticInstructions == null ? "unreadable" : string.Join(";", diagnosticInstructions.Where(instruction => instruction.OpCode == OpCodes.Stsfld || instruction.OpCode == OpCodes.Stfld).Select(instruction => instruction.Member?.ToString()))) + ")";
                    return false;
                }

                if (!TryReadMemberInstructions(saveGame, out var saveBody) ||
                    CountCalls(saveBody, delay) != 1 ||
                    CountCalls(saveBody, slotWriter) != 0 ||
                    CountCalls(saveBody, debugLog) != 1 ||
                    !TryFindDelegateTarget(saveBody, typeof(Action),
                        out MethodInfo delayedAction) ||
                    !IsGeneratedCallback(delayedAction, typeof(PlatformSpecific)) ||
                    !TryReadMemberInstructions(delay, out var delayBody) ||
                    CountCalls(delayBody, addTimer) != 1 ||
                    !TryFindDelegateTarget(delayBody, typeof(GJTimer.VoidDelegate),
                        out MethodInfo timerCallback) ||
                    !IsGeneratedCallback(timerCallback, typeof(PlatformSpecific)) ||
                    !TryReadMemberInstructions(timerCallback, out var timerBody) ||
                    CountCalls(timerBody, actionInvoke) != 1)
                {
                    bool readSaveBody = TryReadMemberInstructions(saveGame, out var diagnosticSaveBody);
                    bool readDelayBody = TryReadMemberInstructions(delay, out var diagnosticDelayBody);
                    MethodInfo diagnosticDelayed = null;
                    bool hasDelayed = readSaveBody && TryFindDelegateTarget(diagnosticSaveBody,
                        typeof(Action), out diagnosticDelayed);
                    MethodInfo diagnosticTimer = null;
                    bool hasTimer = readDelayBody && TryFindDelegateTarget(diagnosticDelayBody,
                        typeof(GJTimer.VoidDelegate), out diagnosticTimer);
                    List<MemberInstruction> diagnosticTimerBody = null;
                    bool readTimerBody = hasTimer && TryReadMemberInstructions(
                        diagnosticTimer, out diagnosticTimerBody);
                    error = "SaveGame no longer schedules one exact delayed Action through the retained one-frame timer callback (readSave=" + readSaveBody +
                        ", delayCalls=" + (readSaveBody ? CountCalls(diagnosticSaveBody, delay).ToString() : "-") +
                        ", slotWriterCalls=" + (readSaveBody ? CountCalls(diagnosticSaveBody, slotWriter).ToString() : "-") +
                        ", logCalls=" + (readSaveBody ? CountCalls(diagnosticSaveBody, debugLog).ToString() : "-") +
                        ", delayed=" + diagnosticDelayed + ", delayedGenerated=" + IsGeneratedCallback(diagnosticDelayed, typeof(PlatformSpecific)) +
                        ", readDelay=" + readDelayBody + ", timerCalls=" + (readDelayBody ? CountCalls(diagnosticDelayBody, addTimer).ToString() : "-") +
                        ", timer=" + diagnosticTimer + ", timerGenerated=" + IsGeneratedCallback(diagnosticTimer, typeof(PlatformSpecific)) +
                        ", readTimer=" + readTimerBody + ", actionInvokes=" + (readTimerBody ? CountCalls(diagnosticTimerBody, actionInvoke).ToString() : "-") + ")";
                    return false;
                }

                // The retained SaveGame body has two logging ternaries and
                // the guarded slot preparation region. All five branches
                // (including the unconditional short branches) are part of
                // the supported graph.
                const int expectedSaveBranches = 5;
                const int expectedSaveHandlers = 0;
                const int expectedDelayBranches = 1;
                const int expectedDelayHandlers = 0;
                if (!HasExactControlFlowShape(saveGame, saveBody,
                        expectedSaveBranches, expectedSaveHandlers, null,
                        out error) ||
                    !HasExactControlFlowShape(delay, delayBody,
                        expectedDelayBranches, expectedDelayHandlers, null,
                        out error))
                {
                    error = "the native payload callback control-flow or exception graph changed: " + error;
                    return false;
                }

                MemberInstruction[] delayInstructions = delayBody.ToArray();
                int timerCall = FindUniqueCall(delayBody, addTimer);
                bool oneFrameDelay = timerCall >= 1 &&
                    delayInstructions.Take(timerCall).Count(instruction =>
                        instruction.OpCode == OpCodes.Ldc_R4 &&
                        instruction.FloatLiteral.HasValue &&
                        instruction.FloatLiteral.Value == 0.001f) == 1;
                if (!oneFrameDelay)
                {
                    error = "DelayByOneFrame no longer schedules the exact retained 0.001-second timer";
                    return false;
                }

                if (!TryReadMemberInstructions(filename,
                        out var filenameInstructions) ||
                    CountCalls(filenameInstructions, debugLogError) != 1)
                {
                    error = "the retained private filename producer no longer has its exact single bounded-failure log";
                    return false;
                }
                bool fixtureFilenameFlow =
                    HasExactControlFlowShape(filename, filenameInstructions, 7, 1,
                        ExceptionHandlingClauseOptions.Finally, out _) &&
                    HasExactFilenameBranches(filenameInstructions, debugLogError);
                bool installedFilenameFlow =
                    HasExactControlFlowShape(filename, filenameInstructions, 6, 1,
                        ExceptionHandlingClauseOptions.Finally, out _) &&
                    HasExactInstalledFilenameBranches(filename,
                        filenameInstructions, debugLogError, out _);
                if (!fixtureFilenameFlow && !installedFilenameFlow)
                {
                    error = "the private slot filename producer does not match an audited loop/finally graph";
                    return false;
                }

                ConstructorInfo slotConstructor = typeof(SaveSlotData).GetConstructor(
                    NativeMembers, null, Type.EmptyTypes, null);
                bool readDelayedBody = TryReadMemberInstructions(delayedAction,
                    out var delayedBody);
                MethodInfo writerCompletion = null;
                bool hasWriterCompletion = readDelayedBody && TryFindDelegateTarget(
                    delayedBody, typeof(PlatformSpecific.OnSaveCompleteDelegate),
                    out writerCompletion);
                List<MemberInstruction> writerCompletionBody = null;
                bool readWriterCompletion = hasWriterCompletion &&
                    TryReadMemberInstructions(writerCompletion,
                        out writerCompletionBody);
                if (!readDelayedBody ||
                    CountCalls(delayedBody, slotWriter) != 1 ||
                    CountCalls(delayedBody, filename) != 1 ||
                    CountCalls(delayedBody, debugLog) != 1 ||
                    slotConstructor == null ||
                    delayedBody.Count(instruction => instruction.OpCode == OpCodes.Newobj &&
                        Equals(instruction.Member, slotConstructor)) != 1 ||
                    CountFieldStores(delayedBody, slotFilename) != 1 ||
                    CountFieldStores(delayedBody, slotSave) != 1 ||
                    !hasWriterCompletion ||
                    !IsGeneratedCallback(writerCompletion, typeof(PlatformSpecific)) ||
                    !readWriterCompletion ||
                    CountCalls(writerCompletionBody, hideDisk) != 1 ||
                    CountCalls(writerCompletionBody, completionInvoke) != 1)
                {
                    error = "the delayed native Action no longer owns one actual null-slot allocation and one pre-writer metadata callsite (read=" + readDelayedBody +
                        ", writer=" + (readDelayedBody ? CountCalls(delayedBody, slotWriter).ToString() : "-") +
                        ", filename=" + (readDelayedBody ? CountCalls(delayedBody, filename).ToString() : "-") +
                        ", ctor=" + (slotConstructor == null ? "missing" : readDelayedBody ? delayedBody.Count(instruction => instruction.OpCode == OpCodes.Newobj && Equals(instruction.Member, slotConstructor)).ToString() : "-") +
                        ", filenameStores=" + (readDelayedBody ? CountFieldStores(delayedBody, slotFilename).ToString() : "-") +
                        ", saveStores=" + (readDelayedBody ? CountFieldStores(delayedBody, slotSave).ToString() : "-") +
                        ", callback=" + hasWriterCompletion +
                        ", callbackGenerated=" + IsGeneratedCallback(writerCompletion, typeof(PlatformSpecific)) +
                        ", callbackBody=" + readWriterCompletion +
                        ", hide=" + (readWriterCompletion ? CountCalls(writerCompletionBody, hideDisk).ToString() : "-") +
                        ", complete=" + (readWriterCompletion ? CountCalls(writerCompletionBody, completionInvoke).ToString() : "-") + ")";
                    return false;
                }

                if (!HasExactControlFlowShape(delayedAction, delayedBody, 2, 0,
                        null, out error) ||
                    !HasExactControlFlowShape(timerCallback, timerBody, 0, 0,
                        null, out error) ||
                    !HasExactControlFlowShape(writerCompletion, writerCompletionBody,
                        0, 0, null, out error))
                {
                    error = "the generated allocator/timer/completion control-flow graph changed: " + error;
                    return false;
                }

                int allocation = delayedBody.FindIndex(instruction =>
                    instruction.OpCode == OpCodes.Newobj &&
                    Equals(instruction.Member, slotConstructor));
                int filenameCall = FindUniqueCall(delayedBody, filename);
                int infoCall = FindUniqueCall(delayedBody, slotWriter);
                int filenameStore = FindUniqueFieldStore(delayedBody, slotFilename);
                int linkedSaveStore = FindUniqueFieldStore(delayedBody, slotSave);
                if (!(allocation >= 0 && allocation < filenameCall &&
                      filenameCall < filenameStore && filenameStore < linkedSaveStore &&
                      linkedSaveStore < infoCall))
                {
                    error = "the real native slot allocator no longer assigns its generated filename and exact save link before SaveSlotInfoAndData";
                    return false;
                }

                Type captureClosureType = delayedAction.DeclaringType;
                FieldInfo[] closureSlotFields = captureClosureType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field =>
                    field.FieldType == typeof(SaveSlotData) && !field.IsStatic).ToArray();
                FieldInfo[] closureSaveFields = captureClosureType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field =>
                    field.FieldType == typeof(GameSave) && !field.IsStatic).ToArray();
                FieldInfo[] closureCompletionFields = captureClosureType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field =>
                    field.FieldType == typeof(
                        PlatformSpecific.OnSaveCompleteDelegate) && !field.IsStatic)
                    .ToArray();
                FieldInfo[] writerUsedCallbackFields = writerCompletionBody.Where(
                        instruction => instruction.OpCode == OpCodes.Ldfld)
                    .Select(instruction => instruction.Member as FieldInfo)
                    .Where(field => field != null &&
                        closureCompletionFields.Contains(field))
                    .Distinct().ToArray();
                FieldInfo[] cachedCompletionFields = delayedBody.Where(instruction =>
                        instruction.OpCode == OpCodes.Ldfld ||
                        instruction.OpCode == OpCodes.Stfld)
                    .Select(instruction => instruction.Member as FieldInfo)
                    .Where(field => field != null &&
                        field.FieldType == typeof(
                            PlatformSpecific.OnSaveCompleteDelegate) &&
                        closureCompletionFields.Contains(field) &&
                        !writerUsedCallbackFields.Contains(field))
                    .Distinct().ToArray();
                FieldInfo[] delayedSlotFields = closureSlotFields;
                FieldInfo[] delayedSaveFields = closureSaveFields;
                FieldInfo[] delayedOriginalCallbackFields = writerUsedCallbackFields;
                FieldInfo[] delayedCallbackFields = cachedCompletionFields;
                FieldInfo[] writerSlotFields = writerCompletion.DeclaringType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field =>
                    field.FieldType == typeof(SaveSlotData) && !field.IsStatic).ToArray();
                FieldInfo[] writerSaveFields = writerCompletion.DeclaringType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field =>
                    field.FieldType == typeof(GameSave) && !field.IsStatic).ToArray();
                FieldInfo[] writerOriginalCallbackFields = writerCompletion.DeclaringType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field =>
                    field.FieldType == typeof(PlatformSpecific.OnSaveCompleteDelegate) &&
                    !field.IsStatic).ToArray();
                if (captureClosureType != writerCompletion.DeclaringType ||
                    closureSlotFields.Length != 1 || closureSaveFields.Length != 1 ||
                    closureCompletionFields.Length != 2 ||
                    writerUsedCallbackFields.Length != 1 ||
                    cachedCompletionFields.Length != 1 ||
                    ReferenceEquals(writerUsedCallbackFields[0],
                        cachedCompletionFields[0]) ||
                    delayedSlotFields.Length != 1 || delayedSaveFields.Length != 1 ||
                    delayedOriginalCallbackFields.Length != 1 ||
                    delayedCallbackFields.Length != 1 ||
                    writerSlotFields.Length != 1 || writerSaveFields.Length != 1 ||
                    writerOriginalCallbackFields.Length != closureCompletionFields.Length ||
                    !writerOriginalCallbackFields.All(closureCompletionFields.Contains) ||
                    !writerOriginalCallbackFields.Contains(writerUsedCallbackFields[0]) ||
                    !Equals(writerSlotFields[0], delayedSlotFields[0]) ||
                    !Equals(writerSaveFields[0], delayedSaveFields[0]) ||
                    !Equals(writerUsedCallbackFields[0],
                        delayedOriginalCallbackFields[0]) ||
                    !Equals(cachedCompletionFields[0], delayedCallbackFields[0]))
                {
                    error = "the generated native callbacks no longer share the exact direct slot/save/cache/original-completion closure (completionFields=" +
                        string.Join(",", closureCompletionFields.Select(field => field.Name)) +
                        "; writerUsed=" + string.Join(",", writerUsedCallbackFields.Select(field => field.Name)) +
                        "; slotFields=" + string.Join(",", delayedSlotFields.Select(field => field.Name)) +
                        "; saveFields=" + string.Join(",", delayedSaveFields.Select(field => field.Name)) +
                        "; delayedAll=" + string.Join(",", delayedAction.DeclaringType.GetFields(
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                            BindingFlags.DeclaredOnly).Select(field => field.Name + ":" + field.FieldType.FullName)) +
                        "; writerAll=" + string.Join(",", writerCompletion.DeclaringType.GetFields(
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                            BindingFlags.DeclaredOnly).Select(field => field.Name + ":" + field.FieldType.FullName)) +
                        "; delayedIL=" + string.Join(" | ", delayedBody.Select(instruction =>
                            instruction.OpCode.Name + " " + instruction.Member + " " + instruction.StringLiteral)) +
                        "; writerIL=" + string.Join(" | ", writerCompletionBody.Select(instruction =>
                            instruction.OpCode.Name + " " + instruction.Member + " " + instruction.StringLiteral)) +
                        "; saveIL=" + string.Join(" | ", saveBody.Select(instruction =>
                            instruction.OpCode.Name + " " + instruction.Member + " " + instruction.StringLiteral)) + ")";
                    return false;
                }

                MemberInstruction[] allocatorBranches = delayedBody.Where(instruction =>
                    instruction.OpCode.FlowControl == FlowControl.Cond_Branch).ToArray();
                int allocationLog = FindUniqueCall(delayedBody, debugLog);
                int writerCallbackConstruction = delayedBody.FindIndex(instruction =>
                    instruction.OpCode == OpCodes.Newobj &&
                    instruction.Member is ConstructorInfo constructor &&
                    constructor.DeclaringType ==
                        typeof(PlatformSpecific.OnSaveCompleteDelegate));
                bool fixtureAllocatorBranches = allocationLog >= 0 &&
                    writerCallbackConstruction >= 0 &&
                    allocatorBranches.Length == 2 &&
                    allocatorBranches.All(instruction =>
                        instruction.OpCode == OpCodes.Brtrue_S) &&
                    allocatorBranches[0].BranchTargets.Length == 1 &&
                    allocatorBranches[0].BranchTargets[0] >
                        delayedBody[allocationLog].InstructionOffset &&
                    allocatorBranches[0].BranchTargets[0] <
                        delayedBody[writerCallbackConstruction].InstructionOffset &&
                    allocatorBranches[1].BranchTargets.Length == 1 &&
                    allocatorBranches[1].BranchTargets[0] >
                        delayedBody[writerCallbackConstruction].InstructionOffset &&
                    allocatorBranches[1].BranchTargets[0] <
                        delayedBody[infoCall].InstructionOffset;
                bool installedAllocatorBranches = HasExactInstalledNativeAllocator(
                    delayedAction, delayedBody, slotConstructor, filename, debugLog,
                    GetExactMethod(typeof(string), "Concat", typeof(string),
                        typeof(string)), slotWriter, delayedSlotFields[0],
                    delayedSaveFields[0], delayedCallbackFields[0], slotFilename,
                    slotSave, out _);
                if (!fixtureAllocatorBranches && !installedAllocatorBranches)
                {
                    error = "the delayed null-slot and cached-completion branches no longer skip only their exact allocation/delegate regions";
                    return false;
                }

                FieldInfo[] timerActionFields = timerCallback.DeclaringType.GetFields(
                    BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(field =>
                    field.FieldType == typeof(Action) && !field.IsStatic).ToArray();
                if (timerActionFields.Length != 1)
                {
                    error = "the one-frame timer callback no longer captures exactly one Action";
                    return false;
                }

                if (!HasExactNativePayloadCallGraphs(saveGame, delay, delayedAction,
                        filename, timerCallback, writerCompletion,
                        captureClosureType,
                        slotConstructor,
                        addTimer, debugLog, debugLogError, hideDisk, slotWriter,
                        actionInvoke, completionInvoke,
                        delayedSlotFields[0], delayedSaveFields[0],
                        delayedOriginalCallbackFields[0], delayedCallbackFields[0],
                        writerSlotFields[0], writerSaveFields[0],
                        writerUsedCallbackFields[0], timerActionFields[0],
                        slotFilename, slotSave, out error))
                {
                    error = "the admitted native payload call/effect graph is not the exact retained allocator graph: " + error;
                    return false;
                }
                if (!HasExactNativePayloadDataflow(delayedAction, delayedBody,
                        filenameInstructions,
                        timerBody, writerCompletionBody, slotConstructor, filename,
                        debugLog, debugLogError, stringConcat2:
                            GetExactMethod(typeof(string), "Concat", typeof(string),
                                typeof(string)), slotWriter, actionInvoke, hideDisk,
                        completionInvoke, delayedSlotFields[0],
                        delayedSaveFields[0], delayedOriginalCallbackFields[0],
                        delayedCallbackFields[0], timerActionFields[0], slotFilename,
                        slotSave, out error))
                {
                    error = "the native payload allocator no longer passes the exact constructed slot/save/callback through its closed branch graph: " + error;
                    return false;
                }

                var candidate = new NativePayloadShapes(encodeShapeEvidence)
                {
                    Bootstrap = bootstrap,
                    IntroFirstShow = introField,
                    SaveGame = saveGame,
                    DelayByOneFrame = delay,
                    AddTimer = addTimer,
                    GetNewSlotFilename = filename,
                    SaveSlotInfoAndData = slotWriter,
                    SaveGameDelayedAction = delayedAction,
                    DelayTimerCallback = timerCallback,
                    SaveGameWriterCompletion = writerCompletion,
                    DelayTimerActionField = timerActionFields[0],
                    SaveGameWriterCallbackField = writerUsedCallbackFields[0],
                    SaveGameWriterSlotField = writerSlotFields[0],
                    SaveGameWriterSaveField = writerSaveFields[0],
                    SaveGameWriterOriginalCallbackField = writerUsedCallbackFields[0],
                    SaveGameDelayedSlotField = delayedSlotFields[0],
                    SaveGameDelayedSaveField = delayedSaveFields[0],
                    SaveGameDelayedOriginalCallbackField = delayedOriginalCallbackFields[0],
                    SaveGameDelayedCachedCompletionField = delayedCallbackFields[0],
                    ClosureLayout = NativePayloadClosureLayout.DirectCapturedFields,
                    DebugLog = debugLog,
                    DebugLogError = debugLogError,
                    SlotFilenameField = slotFilename,
                    SlotLinkedSaveField = slotSave,
                    WriterCompletionDeclaringType = writerCompletion.DeclaringType
                };
                payload = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                payload = null;
                error = "native initial payload shape validation failed: " +
                    exception;
                return false;
            }
        }

        private static bool HasExactControlFlowShape(MethodBase method,
            IList<MemberInstruction> instructions, int branchInstructionCount,
            int exceptionRegionCount, ExceptionHandlingClauseOptions? allowedRegion,
            out string error)
        {
            error = "the method body could not be read";
            MethodBody body;
            byte[] bytes;
            try
            {
                body = method?.GetMethodBody();
                bytes = body?.GetILAsByteArray();
            }
            catch (Exception) { return false; }
            if (body == null || bytes == null || instructions == null ||
                instructions.Count == 0)
                return false;

            var offsets = new HashSet<int>(instructions.Select(item =>
                item.InstructionOffset));
            int branchCount = 0;
            foreach (MemberInstruction instruction in instructions)
            {
                if (instruction.InstructionOffset < 0 ||
                    instruction.EndOffset <= instruction.InstructionOffset ||
                    instruction.EndOffset > bytes.Length)
                {
                    error = "instruction offsets do not describe the complete method body";
                    return false;
                }

                bool branch = instruction.OpCode.FlowControl == FlowControl.Branch ||
                    instruction.OpCode.FlowControl == FlowControl.Cond_Branch;
                if (instruction.OpCode.OperandType == OperandType.InlineSwitch ||
                    (branch && instruction.BranchTargets.Length != 1) ||
                    (!branch && instruction.BranchTargets.Length != 0))
                {
                    error = "the callback graph contains an unsupported switch or malformed branch operand";
                    return false;
                }
                if (!branch) continue;
                branchCount++;
                if (!offsets.Contains(instruction.BranchTargets[0]))
                {
                    error = "a branch escapes the exact decoded method body";
                    return false;
                }
            }
            if (branchCount != branchInstructionCount)
            {
                error = "the branch instruction count changed from " +
                    branchInstructionCount + " to " + branchCount;
                return false;
            }

            ExceptionHandlingClause[] clauses;
            try { clauses = body.ExceptionHandlingClauses.Cast<
                ExceptionHandlingClause>().ToArray(); }
            catch (Exception) { return false; }
            if (clauses.Length != exceptionRegionCount)
            {
                error = "the exception-region count changed from " +
                    exceptionRegionCount + " to " + clauses.Length;
                return false;
            }
            foreach (ExceptionHandlingClause clause in clauses)
            {
                if (allowedRegion == null || clause.Flags != allowedRegion.Value ||
                    clause.TryOffset < 0 || clause.TryLength <= 0 ||
                    clause.TryOffset + clause.TryLength > bytes.Length ||
                    clause.HandlerOffset < 0 || clause.HandlerLength <= 0 ||
                    clause.HandlerOffset + clause.HandlerLength > bytes.Length ||
                    (clause.Flags == ExceptionHandlingClauseOptions.Clause &&
                        clause.CatchType != typeof(Exception)))
                {
                    error = "the exception handler is not the one retained native/harness region";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        private static bool HasExactNativePayloadCallGraphs(MethodInfo saveGame,
            MethodInfo delay, MethodInfo delayedAction, MethodInfo filename,
            MethodInfo timerCallback, MethodInfo writerCompletion,
            Type captureClosureType,
            ConstructorInfo slotConstructor,
            MethodInfo addTimer, MethodInfo debugLog, MethodInfo debugLogError,
            MethodInfo hideDisk, MethodInfo slotWriter, MethodInfo actionInvoke,
            MethodInfo completionInvoke,
            FieldInfo delayedSlotField, FieldInfo delayedSaveField,
            FieldInfo delayedOriginalCallbackField,
            FieldInfo delayedCachedCompletionField, FieldInfo writerSlotField,
            FieldInfo writerSaveField, FieldInfo writerOriginalCallbackField,
            FieldInfo timerActionField, FieldInfo slotFilenameField,
            FieldInfo slotLinkedSaveField, out string error)
        {
            error = "one callback body could not be decoded";
            if (!TryReadMemberInstructions(saveGame, out var saveBody) ||
                !TryReadMemberInstructions(delay, out var delayBody) ||
                !TryReadMemberInstructions(delayedAction, out var allocatorBody) ||
                !TryReadMemberInstructions(filename, out var filenameBody) ||
                !TryReadMemberInstructions(timerCallback, out var timerBody) ||
                !TryReadMemberInstructions(writerCompletion, out var completionBody))
                return false;

            ConstructorInfo allocatorClosureConstructor = GetExactConstructor(
                delayedAction.DeclaringType, Type.EmptyTypes);
            ConstructorInfo timerClosureConstructor = GetExactConstructor(
                timerCallback.DeclaringType, Type.EmptyTypes);
            ConstructorInfo actionConstructor = GetExactConstructor(typeof(Action),
                typeof(object), typeof(IntPtr));
            ConstructorInfo timerDelegateConstructor = GetExactConstructor(
                typeof(GJTimer.VoidDelegate), typeof(object), typeof(IntPtr));
            ConstructorInfo completionDelegateConstructor = GetExactConstructor(
                typeof(PlatformSpecific.OnSaveCompleteDelegate), typeof(object),
                typeof(IntPtr));
            ConstructorInfo allocatedSlotConstructor = slotConstructor;
            if (captureClosureType != delayedAction.DeclaringType ||
                allocatorClosureConstructor == null ||
                timerClosureConstructor == null || actionConstructor == null ||
                timerDelegateConstructor == null || completionDelegateConstructor == null ||
                allocatedSlotConstructor == null)
            {
                error = "a required exact closure/native constructor is unavailable";
                return false;
            }

            MethodInfo stringConcat4 = GetExactMethod(typeof(string), "Concat",
                typeof(string), typeof(string), typeof(string), typeof(string));
            MethodInfo stringConcat2 = GetExactMethod(typeof(string), "Concat",
                typeof(string), typeof(string));
            MethodInfo objectToString = GetExactMethod(typeof(object), "ToString");
            MethodInfo prepareForSave = GetExactMethod(typeof(SaveSlotData),
                "PrepareForSave");
            MethodInfo intToString = GetExactMethod(typeof(int), "ToString");
            MethodInfo listGetEnumerator = GetExactMethod(typeof(List<SaveSlotData>),
                "GetEnumerator");
            Type enumeratorType = typeof(List<SaveSlotData>.Enumerator);
            MethodInfo enumeratorCurrent = enumeratorType.GetProperty("Current",
                BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod();
            MethodInfo enumeratorMoveNext = GetExactMethod(enumeratorType, "MoveNext");
            MethodInfo enumeratorDispose = GetExactMethod(typeof(IDisposable),
                "Dispose");
            MethodInfo stringEquals = GetExactMethod(typeof(string), "op_Equality",
                typeof(string), typeof(string));

            if (stringConcat4 == null || stringConcat2 == null ||
                objectToString == null || prepareForSave == null || intToString == null ||
                listGetEnumerator == null || enumeratorCurrent == null ||
                enumeratorMoveNext == null || enumeratorDispose == null ||
                stringEquals == null)
            {
                error = "a required exact framework/native call signature is unavailable";
                return false;
            }

            var expectedSave = new List<MemberInfo>();
            expectedSave.Add(allocatorClosureConstructor);
            expectedSave.Add(objectToString);
            expectedSave.Add(stringConcat4);
            expectedSave.Add(debugLog);
            expectedSave.Add(hideDisk);
            expectedSave.Add(prepareForSave);
            expectedSave.Add(actionConstructor);
            expectedSave.Add(delay);

            var expectedDelay = new List<MemberInfo>
            {
                timerClosureConstructor, timerDelegateConstructor, addTimer
            };

            var expectedAllocator = new MemberInfo[]
            {
                allocatedSlotConstructor, filename, stringConcat2, debugLog,
                completionDelegateConstructor, slotWriter
            };
            var expectedFilename = new MemberInfo[]
            {
                intToString, listGetEnumerator, enumeratorCurrent, stringEquals,
                enumeratorMoveNext, enumeratorDispose, debugLogError
            };
            var expectedTimer = new MemberInfo[] { actionInvoke };
            var expectedCompletion = new MemberInfo[] { hideDisk, completionInvoke };

            if (!HasExactCallSequence(saveBody, expectedSave) ||
                !HasExactCallSequence(delayBody, expectedDelay) ||
                !HasExactCallSequence(allocatorBody, expectedAllocator) ||
                !HasExactCallSequence(filenameBody, expectedFilename) ||
                !HasExactCallSequence(timerBody, expectedTimer) ||
                !HasExactCallSequence(completionBody, expectedCompletion))
            {
                error = "one or more method bodies contain a changed, missing, reordered, or additional call/effect";
                return false;
            }

            FieldInfo filenameSlots = typeof(PlatformSpecific).GetField("_slots",
                NativeMembers);
            bool saveFieldsExact = HasOnlyFieldAccesses(saveBody, delayedSlotField,
                delayedSaveField, delayedOriginalCallbackField,
                delayedCachedCompletionField, slotFilenameField);
            if (filenameSlots == null || filenameSlots.FieldType !=
                    typeof(List<SaveSlotData>) || !filenameSlots.IsStatic ||
                !saveFieldsExact)
            {
                error = "SaveGame field accesses changed: " + DescribeFieldAccesses(saveBody);
                return false;
            }
            if (!HasOnlyFieldAccesses(delayBody, timerActionField))
            {
                error = "DelayByOneFrame field accesses changed: " + DescribeFieldAccesses(delayBody);
                return false;
            }
            bool allocatorFieldsExact = HasOnlyFieldAccesses(allocatorBody,
                delayedSlotField, delayedSaveField, delayedOriginalCallbackField,
                delayedCachedCompletionField, slotFilenameField, slotLinkedSaveField);
            if (!allocatorFieldsExact)
            {
                error = "delayed allocator field accesses changed: " + DescribeFieldAccesses(allocatorBody);
                return false;
            }
            if (!HasOnlyFieldAccesses(filenameBody, filenameSlots, slotFilenameField))
            {
                error = "filename producer field accesses changed: " + DescribeFieldAccesses(filenameBody);
                return false;
            }
            if (!HasOnlyFieldAccesses(timerBody, timerActionField))
            {
                error = "timer callback field accesses changed: " + DescribeFieldAccesses(timerBody);
                return false;
            }
            if (!HasOnlyFieldAccesses(completionBody,
                    writerSlotField, writerSaveField, writerOriginalCallbackField,
                    delayedOriginalCallbackField))
            {
                error = "completion callback field accesses changed: " + DescribeFieldAccesses(completionBody);
                return false;
            }

            const int saveClosureStoreCount = 1;
            const int timerActionStoreCount = 1;
            var saveStoreExpectations = new List<FieldStoreExpectation>
            {
                new FieldStoreExpectation(delayedSlotField, saveClosureStoreCount),
                new FieldStoreExpectation(delayedSaveField, saveClosureStoreCount),
                new FieldStoreExpectation(delayedOriginalCallbackField,
                    saveClosureStoreCount),
                new FieldStoreExpectation(delayedCachedCompletionField, 1)
            };
            var allocatorStoreExpectations = new List<FieldStoreExpectation>
            {
                new FieldStoreExpectation(slotFilenameField, 1),
                new FieldStoreExpectation(slotLinkedSaveField, 1),
                new FieldStoreExpectation(delayedSlotField, 1),
                new FieldStoreExpectation(delayedCachedCompletionField, 1)
            };
            bool installedNativeSaveGame = HasExactInstalledNativeSaveGame(
                saveGame, saveBody, allocatorClosureConstructor, delayedAction,
                delayedSlotField, delayedSaveField, delayedOriginalCallbackField,
                delayedCachedCompletionField, slotFilenameField, objectToString,
                stringConcat4, debugLog, hideDisk, prepareForSave,
                actionConstructor, delay, out _);
            bool saveStoresExact = HasExactFieldStoreCounts(saveBody,
                    saveStoreExpectations.ToArray()) ||
                (installedNativeSaveGame && HasExactFieldStoreCounts(saveBody,
                    new FieldStoreExpectation(delayedSlotField,
                        saveClosureStoreCount),
                    new FieldStoreExpectation(delayedSaveField,
                        saveClosureStoreCount),
                    new FieldStoreExpectation(delayedOriginalCallbackField,
                        saveClosureStoreCount)));
            bool delayStoresExact = HasExactFieldStoreCounts(delayBody,
                new FieldStoreExpectation(timerActionField, timerActionStoreCount));
            bool allocatorStoresExact = HasExactFieldStoreCounts(allocatorBody,
                allocatorStoreExpectations.ToArray());
            bool filenameStoresExact = HasExactFieldStoreCounts(filenameBody,
                Array.Empty<FieldStoreExpectation>());
            bool timerStoresExact = HasExactFieldStoreCounts(timerBody,
                Array.Empty<FieldStoreExpectation>());
            bool completionStoresExact = HasExactFieldStoreCounts(completionBody,
                Array.Empty<FieldStoreExpectation>());
            if (!saveStoresExact || !delayStoresExact || !allocatorStoresExact ||
                !filenameStoresExact || !timerStoresExact || !completionStoresExact)
            {
                error = "native field-store count changed (save=" + saveStoresExact +
                    ", delay=" + delayStoresExact + ", allocator=" + allocatorStoresExact +
                    ", filename=" + filenameStoresExact + ", timer=" + timerStoresExact +
                    ", completion=" + completionStoresExact + "; save stores=" +
                    DescribeFieldStores(saveBody) + ")";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool HasOnlyFieldAccesses(IEnumerable<MemberInstruction> body,
            params FieldInfo[] allowed)
        {
            if (body == null || allowed == null) return false;
            var set = new HashSet<FieldInfo>(allowed.Where(field => field != null));
            return body.Where(instruction => instruction.Member is FieldInfo)
                .All(instruction => set.Contains((FieldInfo)instruction.Member));
        }

        private static string DescribeFieldAccesses(IEnumerable<MemberInstruction> body) =>
            string.Join(";", body.Where(instruction => instruction.Member is FieldInfo)
                .Select(instruction => instruction.OpCode.Name + " " +
                    instruction.Member.DeclaringType?.FullName + "::" +
                    instruction.Member.Name));

        private static string DescribeFieldStores(IEnumerable<MemberInstruction> body) =>
            string.Join(";", body.Where(instruction =>
                    instruction.OpCode == OpCodes.Stfld ||
                    instruction.OpCode == OpCodes.Stsfld)
                .Select(instruction => instruction.OpCode.Name + " " +
                    instruction.Member.DeclaringType?.FullName + "::" +
                    instruction.Member.Name));

        private sealed class FieldStoreExpectation
        {
            internal readonly FieldInfo Field;
            internal readonly int Count;

            internal FieldStoreExpectation(FieldInfo field, int count)
            {
                Field = field;
                Count = count;
            }
        }

        private static bool HasExactFieldStoreCounts(
            IEnumerable<MemberInstruction> body,
            params FieldStoreExpectation[] expected)
        {
            if (body == null || expected == null || expected.Any(item =>
                    item == null || item.Field == null || item.Count < 0) ||
                expected.Select(item => item.Field).Distinct().Count() != expected.Length)
                return false;
            FieldInfo[] allowed = expected.Select(item => item.Field).ToArray();
            FieldInfo[] stores = body.Where(instruction =>
                    instruction.OpCode == OpCodes.Stfld ||
                    instruction.OpCode == OpCodes.Stsfld)
                .Select(instruction => instruction.Member as FieldInfo).ToArray();
            if (stores.Any(field => field == null || !allowed.Contains(field))) return false;
            foreach (FieldStoreExpectation item in expected)
                if (stores.Count(candidate => Equals(candidate, item.Field)) !=
                    item.Count) return false;
            return stores.Length == expected.Sum(item => item.Count);
        }

        private static bool HasExactCallSequence(IEnumerable<MemberInstruction> body,
            IEnumerable<MemberInfo> expected)
        {
            if (body == null || expected == null) return false;
            MemberInfo[] actual = body.Where(instruction =>
                    instruction.OpCode.FlowControl == FlowControl.Call)
                .Select(instruction => instruction.Member).ToArray();
            MemberInfo[] wanted = expected.ToArray();
            return actual.Length == wanted.Length && actual.SequenceEqual(wanted);
        }

        private static bool HasExactInstalledNativeSaveGame(
            MethodInfo saveGame, IList<MemberInstruction> body,
            ConstructorInfo closureConstructor, MethodInfo delayedAction,
            FieldInfo slotField, FieldInfo saveField, FieldInfo originalCallbackField,
            FieldInfo cachedCompletionField, FieldInfo slotFilenameField,
            MethodInfo objectToString, MethodInfo stringConcat4, MethodInfo debugLog,
            MethodInfo hideDisk, MethodInfo prepareForSave,
            ConstructorInfo actionConstructor, MethodInfo delay,
            out string error)
        {
            error = "the installed SaveGame method/body is unavailable";
            if (saveGame == null || body == null || body.Count != 45 ||
                closureConstructor == null || delayedAction == null || slotField == null ||
                saveField == null || originalCallbackField == null ||
                cachedCompletionField == null || slotFilenameField == null ||
                objectToString == null || stringConcat4 == null || debugLog == null ||
                hideDisk == null || prepareForSave == null || actionConstructor == null ||
                delay == null)
                return false;

            MethodBody methodBody;
            LocalVariableInfo[] locals;
            ExceptionHandlingClause[] handlers;
            List<MemberInstruction> closureConstructorBody;
            try
            {
                methodBody = saveGame.GetMethodBody();
                locals = methodBody?.LocalVariables.ToArray();
                handlers = methodBody?.ExceptionHandlingClauses.Cast<
                    ExceptionHandlingClause>().ToArray();
                if (!TryReadMemberInstructions(closureConstructor,
                        out closureConstructorBody))
                    return false;
            }
            catch (Exception)
            {
                return false;
            }
            Type[] parameterTypes = saveGame.GetParameters().Select(parameter =>
                parameter.ParameterType).ToArray();
            Type closureType = delayedAction.DeclaringType;
            ConstructorInfo objectConstructor = GetExactConstructor(typeof(object));
            bool metadataMatches = methodBody != null && methodBody.InitLocals &&
                locals != null && locals.Length == 1 &&
                locals[0].LocalType == closureType && handlers != null &&
                handlers.Length == 0 && saveGame.IsStatic &&
                saveGame.ReturnType == typeof(void) && parameterTypes.SequenceEqual(
                    new[] { typeof(SaveSlotData), typeof(GameSave),
                        typeof(PlatformSpecific.OnSaveCompleteDelegate) }) &&
                closureConstructor.DeclaringType == closureType &&
                closureConstructor.GetParameters().Length == 0 &&
                objectConstructor != null && closureConstructorBody.Count == 3 &&
                IsOp(closureConstructorBody, 0, OpCodes.Ldarg_0) &&
                IsOp(closureConstructorBody, 1, OpCodes.Call) &&
                Equals(closureConstructorBody[1].Member, objectConstructor) &&
                IsOp(closureConstructorBody, 2, OpCodes.Ret) &&
                delayedAction.DeclaringType == closureType &&
                delayedAction.ReturnType == typeof(void) &&
                delayedAction.GetParameters().Length == 0;
            if (!metadataMatches)
            {
                error = "the installed SaveGame fresh-closure/local metadata differs";
                return false;
            }

            bool exactFields =
                IsFieldOp(body, 4, OpCodes.Stfld, slotField) &&
                IsFieldOp(body, 7, OpCodes.Stfld, saveField) &&
                IsFieldOp(body, 10, OpCodes.Stfld, originalCallbackField) &&
                IsFieldOp(body, 13, OpCodes.Ldfld, slotField) &&
                IsFieldOp(body, 22, OpCodes.Ldfld, slotField) &&
                IsFieldOp(body, 25, OpCodes.Ldfld, slotField) &&
                IsFieldOp(body, 26, OpCodes.Ldfld, slotFilenameField) &&
                IsFieldOp(body, 32, OpCodes.Ldfld, slotField) &&
                IsFieldOp(body, 38, OpCodes.Ldfld, slotField) &&
                body.Where(instruction => instruction.OpCode == OpCodes.Stfld ||
                        instruction.OpCode == OpCodes.Ldfld)
                    .All(instruction => instruction.Member is FieldInfo field &&
                        (Equals(field, slotField) || Equals(field, saveField) ||
                         Equals(field, originalCallbackField) ||
                         Equals(field, slotFilenameField)));
            bool exactBranches =
                body[15].OpCode == OpCodes.Brtrue_S &&
                body[18].OpCode == OpCodes.Br_S &&
                body[23].OpCode == OpCodes.Brfalse_S &&
                body[27].OpCode == OpCodes.Br_S &&
                body[33].OpCode == OpCodes.Brfalse_S &&
                IsBranchTarget(body, 15, body[19].InstructionOffset) &&
                IsBranchTarget(body, 18, body[20].InstructionOffset) &&
                IsBranchTarget(body, 23, body[28].InstructionOffset) &&
                IsBranchTarget(body, 27, body[29].InstructionOffset) &&
                IsBranchTarget(body, 33, body[40].InstructionOffset) &&
                body.Count(instruction => instruction.OpCode.FlowControl ==
                    FlowControl.Cond_Branch) == 3 &&
                body.Count(instruction => instruction.OpCode.FlowControl ==
                    FlowControl.Branch) == 2;
            MethodInfo callbackTarget = body[41].Member as MethodInfo;
            bool exactCallsAndFlow =
                IsOp(body, 0, OpCodes.Newobj) &&
                    Equals(body[0].Member, closureConstructor) &&
                IsLocalStore(body, 1) && body[1].LocalIndex == 0 &&
                IsLocalLoad(body, 2) && body[2].LocalIndex == 0 &&
                IsOp(body, 3, OpCodes.Ldarg_0) &&
                IsLocalLoad(body, 5) && body[5].LocalIndex == 0 &&
                IsOp(body, 6, OpCodes.Ldarg_1) &&
                IsLocalLoad(body, 8) && body[8].LocalIndex == 0 &&
                IsOp(body, 9, OpCodes.Ldarg_2) &&
                IsStringOp(body, 11, "SaveGame, slot = ") &&
                IsLocalLoad(body, 12) && body[12].LocalIndex == 0 &&
                IsOp(body, 14, OpCodes.Dup) &&
                IsOp(body, 16, OpCodes.Pop) &&
                IsOp(body, 17, OpCodes.Ldnull) &&
                IsOp(body, 19, OpCodes.Callvirt) &&
                    Equals(body[19].Member, objectToString) &&
                IsStringOp(body, 20, ", filename = ") &&
                IsLocalLoad(body, 21) && body[21].LocalIndex == 0 &&
                IsOp(body, 24, OpCodes.Ldloc_0) &&
                IsStringOp(body, 28, "null") &&
                IsOp(body, 29, OpCodes.Call) &&
                    Equals(body[29].Member, stringConcat4) &&
                IsOp(body, 30, OpCodes.Call) && Equals(body[30].Member, debugLog) &&
                IsLocalLoad(body, 31) && body[31].LocalIndex == 0 &&
                IsOp(body, 34, OpCodes.Ldc_I4_1) &&
                IsOp(body, 35, OpCodes.Ldc_I4_1) &&
                IsOp(body, 36, OpCodes.Call) && Equals(body[36].Member, hideDisk) &&
                IsLocalLoad(body, 37) && body[37].LocalIndex == 0 &&
                IsOp(body, 39, OpCodes.Callvirt) &&
                    Equals(body[39].Member, prepareForSave) &&
                IsLocalLoad(body, 40) && body[40].LocalIndex == 0 &&
                IsOp(body, 41, OpCodes.Ldftn) && callbackTarget != null &&
                callbackTarget == delayedAction &&
                IsOp(body, 42, OpCodes.Newobj) &&
                    Equals(body[42].Member, actionConstructor) &&
                IsOp(body, 43, OpCodes.Call) && Equals(body[43].Member, delay) &&
                IsOp(body, 44, OpCodes.Ret);
            if (!exactFields || !exactBranches || !exactCallsAndFlow)
            {
                error = "the installed SaveGame instruction/field/branch recipe differs" +
                    " (fields=" + exactFields + "; branches=" + exactBranches +
                    "; flow=" + exactCallsAndFlow + ")";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool HasExactInstalledNativeAllocator(
            MethodInfo allocatorMethod, IList<MemberInstruction> body,
            ConstructorInfo slotConstructor, MethodInfo filename,
            MethodInfo debugLog, MethodInfo stringConcat2, MethodInfo slotWriter,
            FieldInfo slotField, FieldInfo saveField,
            FieldInfo cachedCompletionField, FieldInfo slotFilenameField,
            FieldInfo slotLinkedSaveField, out string error)
        {
            error = "the installed delayed allocator method/body is unavailable";
            if (allocatorMethod == null || body == null || body.Count != 38 ||
                slotConstructor == null || filename == null || debugLog == null ||
                stringConcat2 == null || slotWriter == null || slotField == null ||
                saveField == null || cachedCompletionField == null ||
                slotFilenameField == null || slotLinkedSaveField == null)
                return false;

            MethodBody methodBody;
            try { methodBody = allocatorMethod.GetMethodBody(); }
            catch (Exception) { return false; }
            ConstructorInfo callbackConstructor = GetExactConstructor(
                typeof(PlatformSpecific.OnSaveCompleteDelegate), typeof(object),
                typeof(IntPtr));
            MethodInfo callbackTarget = body[30].Member as MethodInfo;
            LocalVariableInfo[] locals;
            ExceptionHandlingClause[] handlers;
            try
            {
                locals = methodBody?.LocalVariables.ToArray();
                handlers = methodBody?.ExceptionHandlingClauses.Cast<
                    ExceptionHandlingClause>().ToArray();
            }
            catch (Exception)
            {
                return false;
            }
            bool methodHeaderMatches = methodBody != null &&
                methodBody.InitLocals && locals != null && locals.Length == 1 &&
                locals[0].LocalType ==
                    typeof(PlatformSpecific.OnSaveCompleteDelegate) &&
                handlers != null && handlers.Length == 0 &&
                !allocatorMethod.IsStatic && allocatorMethod.ReturnType == typeof(void) &&
                allocatorMethod.GetParameters().Length == 0 &&
                slotConstructor.DeclaringType == typeof(SaveSlotData) &&
                slotConstructor.GetParameters().Length == 0 &&
                callbackConstructor != null && callbackTarget != null &&
                callbackTarget.DeclaringType == allocatorMethod.DeclaringType &&
                IsGeneratedCallback(callbackTarget, typeof(PlatformSpecific)) &&
                callbackTarget.ReturnType == typeof(void) &&
                callbackTarget.GetParameters().Length == 1 &&
                callbackTarget.GetParameters()[0].ParameterType ==
                    typeof(SaveSlotData);
            if (!methodHeaderMatches)
            {
                error = "the installed delayed allocator closure/local/callback metadata differs";
                return false;
            }

            bool exactFields =
                IsFieldOp(body, 1, OpCodes.Ldfld, slotField) &&
                IsFieldOp(body, 7, OpCodes.Stfld, slotFilenameField) &&
                IsFieldOp(body, 10, OpCodes.Ldfld, saveField) &&
                IsFieldOp(body, 11, OpCodes.Stfld, slotLinkedSaveField) &&
                IsFieldOp(body, 12, OpCodes.Stfld, slotField) &&
                IsFieldOp(body, 15, OpCodes.Ldfld, slotField) &&
                IsFieldOp(body, 16, OpCodes.Ldfld, slotFilenameField) &&
                IsFieldOp(body, 20, OpCodes.Ldfld, slotField) &&
                IsFieldOp(body, 22, OpCodes.Ldfld, saveField) &&
                IsFieldOp(body, 24, OpCodes.Ldfld, cachedCompletionField) &&
                IsFieldOp(body, 34, OpCodes.Stfld, cachedCompletionField) &&
                HasExactFieldStoreCounts(body,
                    new FieldStoreExpectation(slotFilenameField, 1),
                    new FieldStoreExpectation(slotLinkedSaveField, 1),
                    new FieldStoreExpectation(slotField, 1),
                    new FieldStoreExpectation(cachedCompletionField, 1));
            bool exactBranches = body[2].OpCode == OpCodes.Brtrue_S &&
                body[26].OpCode == OpCodes.Brtrue_S &&
                IsBranchTarget(body, 2, body[19].InstructionOffset) &&
                IsBranchTarget(body, 26, body[36].InstructionOffset) &&
                body.Count(instruction => instruction.OpCode.FlowControl ==
                    FlowControl.Cond_Branch) == 2 &&
                body.Count(instruction => instruction.OpCode.FlowControl ==
                    FlowControl.Branch) == 0;
            bool exactCalls =
                IsOp(body, 4, OpCodes.Newobj) &&
                Equals(body[4].Member, slotConstructor) &&
                IsOp(body, 6, OpCodes.Call) && Equals(body[6].Member, filename) &&
                IsOp(body, 17, OpCodes.Call) &&
                    Equals(body[17].Member, stringConcat2) &&
                IsOp(body, 18, OpCodes.Call) && Equals(body[18].Member, debugLog) &&
                IsOp(body, 30, OpCodes.Ldftn) &&
                IsOp(body, 31, OpCodes.Newobj) &&
                    Equals(body[31].Member, callbackConstructor) &&
                IsOp(body, 36, OpCodes.Call) && Equals(body[36].Member, slotWriter) &&
                CountCalls(body, filename) == 1 &&
                CountCalls(body, stringConcat2) == 1 &&
                CountCalls(body, debugLog) == 1 &&
                CountCalls(body, slotWriter) == 1;
            bool exactFlow =
                IsOp(body, 0, OpCodes.Ldarg_0) &&
                IsOp(body, 3, OpCodes.Ldarg_0) &&
                IsOp(body, 5, OpCodes.Dup) &&
                IsOp(body, 8, OpCodes.Dup) &&
                IsOp(body, 9, OpCodes.Ldarg_0) &&
                IsStringOp(body, 13, "Created a new save filename = ") &&
                IsOp(body, 14, OpCodes.Ldarg_0) &&
                IsOp(body, 21, OpCodes.Ldarg_0) &&
                IsOp(body, 23, OpCodes.Ldarg_0) &&
                IsOp(body, 25, OpCodes.Dup) &&
                IsOp(body, 27, OpCodes.Pop) &&
                IsOp(body, 28, OpCodes.Ldarg_0) &&
                IsOp(body, 29, OpCodes.Ldarg_0) &&
                Equals(GetGeneratedMethodByDelegateConstructor(body, 31),
                    callbackTarget) &&
                IsOp(body, 32, OpCodes.Dup) &&
                IsLocalStore(body, 33) && body[33].LocalIndex == 0 &&
                IsLocalLoad(body, 35) && body[35].LocalIndex == 0 &&
                IsOp(body, 37, OpCodes.Ret);
            if (!exactFields || !exactBranches || !exactCalls || !exactFlow)
            {
                error = "the installed delayed allocator instruction/field/branch recipe differs" +
                    " (fields=" + exactFields + "; branches=" + exactBranches +
                    "; calls=" + exactCalls + "; flow=" + exactFlow + ")";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool HasExactNativePayloadDataflow(MethodInfo allocatorMethod,
            List<MemberInstruction> allocatorBody,
            List<MemberInstruction> filenameBody,
            List<MemberInstruction> timerBody,
            List<MemberInstruction> completionBody,
            ConstructorInfo slotConstructor, MethodInfo filename,
            MethodInfo debugLog, MethodInfo debugLogError,
            MethodInfo stringConcat2, MethodInfo slotWriter,
            MethodInfo actionInvoke, MethodInfo hideDisk,
            MethodInfo completionInvoke,
            FieldInfo delayedSlotField, FieldInfo delayedSaveField,
            FieldInfo delayedOriginalCallbackField,
            FieldInfo delayedCachedCompletionField, FieldInfo timerActionField,
            FieldInfo slotFilenameField, FieldInfo slotLinkedSaveField,
            out string error)
        {
            error = "the native delayed allocator could not be decoded";
            bool installedNativeAllocator = HasExactInstalledNativeAllocator(
                allocatorMethod, allocatorBody, slotConstructor, filename,
                debugLog, stringConcat2, slotWriter, delayedSlotField,
                delayedSaveField, delayedCachedCompletionField,
                slotFilenameField, slotLinkedSaveField, out _);
            if (!installedNativeAllocator)
            {
            int allocation = allocatorBody?.FindIndex(instruction =>
                instruction.OpCode == OpCodes.Newobj &&
                Equals(instruction.Member, slotConstructor)) ?? -1;
            int filenameCall = FindUniqueCall(allocatorBody, filename);
            int allocationLog = FindUniqueCall(allocatorBody, debugLog);
            int writerCall = FindUniqueCall(allocatorBody, slotWriter);
            int cachedLoad = allocatorBody?.FindIndex(instruction =>
                instruction.OpCode == OpCodes.Ldfld &&
                Equals(instruction.Member, delayedCachedCompletionField)) ?? -1;
            int cachedDelegateConstruction = allocatorBody?.FindIndex(instruction =>
                instruction.OpCode == OpCodes.Newobj &&
                instruction.Member is ConstructorInfo constructor &&
                constructor.DeclaringType == typeof(
                    PlatformSpecific.OnSaveCompleteDelegate)) ?? -1;
            bool allocationReceiverMatches =
                IsOp(allocatorBody, allocation - 1, OpCodes.Ldarg_0);
            bool allocatedSaveAndSlotStoresMatch =
                IsOp(allocatorBody, allocation + 5, OpCodes.Ldarg_0) &&
                IsFieldOp(allocatorBody, allocation + 6, OpCodes.Ldfld,
                    delayedSaveField) &&
                IsFieldOp(allocatorBody, allocation + 7, OpCodes.Stfld,
                    slotLinkedSaveField) &&
                IsFieldOp(allocatorBody, allocation + 8, OpCodes.Stfld,
                    delayedSlotField);
            int afterAllocationInitializer = allocation + 9;
            if (allocation < 2 || filenameCall != allocation + 2 ||
                !allocationReceiverMatches ||
                !IsOp(allocatorBody, allocation + 1, OpCodes.Dup) ||
                !IsFieldOp(allocatorBody, allocation + 3, OpCodes.Stfld,
                    slotFilenameField) ||
                !IsOp(allocatorBody, allocation + 4, OpCodes.Dup) ||
                !allocatedSaveAndSlotStoresMatch)
            {
                error = "SaveSlotData constructor, filename, linked save and parent slot stores are not one exact object-initializer stack flow";
                return false;
            }

            int nextAllocatorInstruction = afterAllocationInitializer;
            int allocationLogOffset = nextAllocatorInstruction + 5;
            if (allocationLog != allocationLogOffset ||
                !IsStringOp(allocatorBody, nextAllocatorInstruction,
                    "Created a new save filename = ") ||
                !IsOp(allocatorBody, nextAllocatorInstruction + 1,
                    OpCodes.Ldarg_0) ||
                !IsFieldOp(allocatorBody, nextAllocatorInstruction + 2,
                    OpCodes.Ldfld, delayedSlotField) ||
                !IsFieldOp(allocatorBody, nextAllocatorInstruction + 3,
                    OpCodes.Ldfld,
                    slotFilenameField) ||
                !IsMethodOp(allocatorBody, nextAllocatorInstruction + 4,
                    stringConcat2) ||
                writerCall <= cachedDelegateConstruction ||
                cachedLoad < 0 || cachedDelegateConstruction < 0 ||
                !IsOp(allocatorBody, cachedLoad + 1, OpCodes.Dup) ||
                !IsLocalStore(allocatorBody, cachedLoad + 2) ||
                !IsBranchOp(allocatorBody, cachedLoad + 3, OpCodes.Brtrue_S) ||
                !IsOp(allocatorBody, cachedDelegateConstruction - 2,
                    OpCodes.Ldarg_0) ||
                !IsMethodOperand(allocatorBody, cachedDelegateConstruction - 1,
                    GetGeneratedMethodByDelegateConstructor(allocatorBody,
                        cachedDelegateConstruction)) ||
                !IsOp(allocatorBody, cachedDelegateConstruction + 1,
                    OpCodes.Dup) ||
                !IsLocalStore(allocatorBody, cachedDelegateConstruction + 2) ||
                !IsFieldOp(allocatorBody, cachedDelegateConstruction + 3,
                    OpCodes.Stfld, delayedCachedCompletionField) ||
                !IsLocalLoad(allocatorBody, cachedDelegateConstruction + 4) ||
                !IsLocalStore(allocatorBody, cachedDelegateConstruction + 5) ||
                writerCall < 2 ||
                !IsLocalLoad(allocatorBody, writerCall - 2) ||
                !IsLocalLoad(allocatorBody, writerCall - 1) ||
                !IsBranchTarget(allocatorBody, cachedLoad + 3,
                    allocatorBody[writerCall - 2].InstructionOffset))
            {
                error = "the generated cached completion branch no longer constructs the exact writer callback and rejoins at its writer arguments";
                return false;
            }

            MemberInstruction[] allocatorBranches = allocatorBody.Where(
                instruction => instruction.OpCode.FlowControl == FlowControl.Cond_Branch)
                .ToArray();
            int nullSlotBranchIndex = allocatorBody.Select((instruction, index) =>
                    new { instruction, index })
                .Where(pair => pair.instruction.OpCode == OpCodes.Brtrue_S &&
                    pair.instruction.BranchTargets.Length == 1 &&
                    pair.instruction.BranchTargets[0] > allocatorBody[allocationLog].InstructionOffset &&
                    pair.instruction.BranchTargets[0] < allocatorBody[cachedDelegateConstruction].InstructionOffset)
                .Select(pair => pair.index).DefaultIfEmpty(-1).Single();
            if (allocatorBranches.Length != 2 || nullSlotBranchIndex < 0 ||
                !IsBranchTarget(allocatorBody, nullSlotBranchIndex,
                    allocatorBody[allocationLog + 1].InstructionOffset) ||
                !IsBranchTarget(allocatorBody, cachedLoad + 3,
                    allocatorBody[writerCall - 2].InstructionOffset))
            {
                error = "the null-slot and cached-completion branches do not rejoin at the exact post-log and pre-writer boundaries";
                return false;
            }
            }

            MemberInstruction[] timerCalls = timerBody?.Where(instruction =>
                    instruction.OpCode.FlowControl == FlowControl.Call).ToArray();
            if (timerBody == null || timerBody.Count != 4 ||
                !IsOp(timerBody, 0, OpCodes.Ldarg_0) ||
                !IsFieldOp(timerBody, 1, OpCodes.Ldfld, timerActionField) ||
                !IsMethodOp(timerBody, 2, actionInvoke) ||
                !IsOp(timerBody, 3, OpCodes.Ret) || timerCalls?.Length != 1)
            {
                error = "the one-frame callback does not invoke exactly its captured delayed Action";
                return false;
            }

            if (filenameBody == null ||
                !(HasExactFilenameBranches(filenameBody, debugLogError) ||
                  HasExactInstalledFilenameBranches(filename, filenameBody,
                      debugLogError, out _)) ||
                completionBody == null || completionBody.Count != 8 ||
                !IsOp(completionBody, 0, OpCodes.Ldc_I4_1) ||
                !IsOp(completionBody, 1, OpCodes.Ldc_I4_0) ||
                !IsMethodOp(completionBody, 2, hideDisk) ||
                !IsOp(completionBody, 3, OpCodes.Ldarg_0) ||
                !IsFieldOp(completionBody, 4, OpCodes.Ldfld,
                    delayedOriginalCallbackField) ||
                !IsOp(completionBody, 5, OpCodes.Ldarg_1) ||
                !IsMethodOp(completionBody, 6, completionInvoke) ||
                !IsOp(completionBody, 7, OpCodes.Ret))
            {
                error = "the filename search branch graph or cached callback receiver/argument flow changed";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool HasExactFilenameBranches(
            List<MemberInstruction> body, MethodInfo debugLogError)
        {
            MemberInstruction[] branches = body.Where(instruction =>
                    instruction.OpCode.FlowControl == FlowControl.Branch ||
                    instruction.OpCode.FlowControl == FlowControl.Cond_Branch)
                .ToArray();
            int errorCall = FindUniqueCall(body, debugLogError);
            int firstToString = body.FindIndex(instruction =>
                instruction.OpCode.FlowControl == FlowControl.Call &&
                instruction.Member is MethodInfo method && method.Name == "ToString" &&
                method.DeclaringType == typeof(int));
            int moveNext = body.FindIndex(instruction =>
                instruction.Member is MethodInfo method && method.Name == "MoveNext" &&
                method.DeclaringType == typeof(List<SaveSlotData>.Enumerator));
            int current = body.FindIndex(instruction =>
                instruction.Member is MethodInfo method && method.Name == "get_Current" &&
                method.DeclaringType == typeof(List<SaveSlotData>.Enumerator));
            int equals = body.FindIndex(instruction =>
                instruction.Member is MethodInfo method && method.Name == "op_Equality" &&
                method.DeclaringType == typeof(string));
            int ret = body.FindLastIndex(instruction => instruction.OpCode == OpCodes.Ret);
            if (branches.Length != 7 || errorCall < 0 || firstToString < 0 ||
                moveNext < 0 || current < 0 || equals < 0 || ret < 0)
                return false;

            int[] targets = branches.Select(branch => branch.BranchTargets.Length == 1
                ? Array.IndexOf(body.Select(instruction => instruction.InstructionOffset)
                    .ToArray(), branch.BranchTargets[0]) : -1).ToArray();
            if (targets.Any(target => target < 0)) return false;
            int equalityBranch = Array.FindIndex(body.ToArray(), instruction =>
                instruction.OpCode.FlowControl == FlowControl.Cond_Branch &&
                instruction.InstructionOffset > body[equals].InstructionOffset &&
                instruction.InstructionOffset < body[moveNext].InstructionOffset);
            int loopCounter = branches[0].BranchTargets[0];
            int enumeratorBody = body[current - 1].InstructionOffset;
            int moveNextReceiver = body[moveNext - 1].InstructionOffset;
            int endFinally = body.FindIndex(instruction =>
                instruction.OpCode == OpCodes.Endfinally);
            return branches[0].OpCode == OpCodes.Br_S &&
                branches[1].OpCode == OpCodes.Br_S &&
                branches[2].OpCode == OpCodes.Brfalse_S &&
                branches[3].OpCode == OpCodes.Brtrue_S &&
                branches[4].OpCode == OpCodes.Leave_S &&
                branches[5].OpCode == OpCodes.Brtrue_S &&
                branches[6].OpCode == OpCodes.Ble_S &&
                branches[0].BranchTargets[0] == branches[5].BranchTargets[0] &&
                branches[1].BranchTargets[0] == moveNextReceiver &&
                equalityBranch >= 0 &&
                branches[2].InstructionOffset == body[equalityBranch].InstructionOffset &&
                branches[2].BranchTargets[0] == moveNextReceiver &&
                branches[3].BranchTargets[0] == enumeratorBody &&
                endFinally >= 0 && endFinally + 1 < body.Count &&
                branches[4].BranchTargets[0] ==
                    body[endFinally + 1].InstructionOffset &&
                branches[6].BranchTargets[0] ==
                    body[firstToString - 1].InstructionOffset &&
                loopCounter == branches[5].BranchTargets[0] &&
                errorCall > firstToString;
        }

        private static bool HasExactInstalledFilenameBranches(
            MethodInfo filename, IList<MemberInstruction> body,
            MethodInfo debugLogError, out string error)
        {
            error = "the installed filename method/body is unavailable";
            if (filename == null || body == null || body.Count != 42 ||
                debugLogError == null)
                return false;

            MethodBody methodBody;
            byte[] ilBytes;
            LocalVariableInfo[] locals;
            ExceptionHandlingClause[] handlers;
            try
            {
                methodBody = filename.GetMethodBody();
                ilBytes = methodBody?.GetILAsByteArray();
                locals = methodBody?.LocalVariables.ToArray();
                handlers = methodBody?.ExceptionHandlingClauses.Cast<
                    ExceptionHandlingClause>().ToArray();
            }
            catch (Exception)
            {
                return false;
            }
            Type[] expectedLocals =
            {
                typeof(int), typeof(string), typeof(bool),
                typeof(List<SaveSlotData>.Enumerator)
            };
            if (locals != null)
                foreach (LocalVariableInfo local in locals)
                    if (local.IsPinned)
                    {
                        error = "the installed filename method contains a pinned local";
                        return false;
                    }
            if (methodBody == null || ilBytes == null || ilBytes.Length != 101 ||
                !methodBody.InitLocals || methodBody.MaxStackSize != 3 ||
                locals == null || locals.Length != expectedLocals.Length ||
                !locals.Select(local => local.LocalType).SequenceEqual(
                    expectedLocals) ||
                handlers == null || handlers.Length != 1 ||
                handlers[0].Flags != ExceptionHandlingClauseOptions.Finally ||
                handlers[0].TryOffset != 0x23 ||
                handlers[0].TryLength != 0x23 ||
                handlers[0].HandlerOffset != 0x46 ||
                handlers[0].HandlerLength != 0x0e)
            {
                error = "the installed filename local/exception shape differs";
                return false;
            }

            MemberInstruction[] branches = body.Where(instruction =>
                    instruction.OpCode.FlowControl == FlowControl.Branch ||
                    instruction.OpCode.FlowControl == FlowControl.Cond_Branch)
                .ToArray();
            if (branches.Length != 6) return false;

            FieldInfo slots = typeof(PlatformSpecific).GetField("_slots",
                NativeMembers);
            FieldInfo slotFilename = typeof(SaveSlotData).GetField(
                "filename_no_extension", NativeMembers);
            MethodInfo intToString = GetExactMethod(typeof(int), "ToString");
            MethodInfo getEnumerator = GetExactMethod(typeof(List<SaveSlotData>),
                "GetEnumerator");
            Type enumeratorType = typeof(List<SaveSlotData>.Enumerator);
            MethodInfo current = enumeratorType.GetProperty("Current",
                BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod();
            MethodInfo moveNext = GetExactMethod(enumeratorType, "MoveNext");
            MethodInfo stringEquals = GetExactMethod(typeof(string),
                "op_Equality", typeof(string), typeof(string));
            MethodInfo dispose = GetExactMethod(typeof(IDisposable), "Dispose");

            int[] branchIndexes = body.Select((instruction, index) =>
                    new { instruction, index })
                .Where(pair => pair.instruction.OpCode.FlowControl ==
                        FlowControl.Branch || pair.instruction.OpCode.FlowControl ==
                        FlowControl.Cond_Branch)
                .Select(pair => pair.index).ToArray();
            int[] expectedBranchIndexes = { 8, 17, 23, 28, 29, 35 };
            int[] expectedTargetIndexes = { 38, 26, 26, 18, 34, 2 };
            int[] instructionOffsets = body.Select(instruction =>
                instruction.InstructionOffset).ToArray();

            if (slots == null || !slots.IsStatic ||
                slots.FieldType != typeof(List<SaveSlotData>) ||
                slotFilename == null || slotFilename.IsStatic ||
                slotFilename.FieldType != typeof(string) || intToString == null ||
                getEnumerator == null || current == null || moveNext == null ||
                stringEquals == null || dispose == null)
            {
                error = "the installed filename member identities differ" +
                    " (slots=" + (slots != null) + "/static=" + slots?.IsStatic +
                    "/type=" +
                    (slots?.FieldType?.FullName ?? "<missing>") +
                    "; filename=" + (slotFilename != null) + "/static=" +
                    slotFilename?.IsStatic + "/type=" +
                    (slotFilename?.FieldType?.FullName ?? "<missing>") +
                    "; methods=" + (intToString != null) + "/" +
                    (getEnumerator != null) + "/" + (current != null) + "/" +
                    (moveNext != null) + "/" + (stringEquals != null) + "/" +
                    (dispose != null) + ")";
                return false;
            }
            if (!branchIndexes.SequenceEqual(expectedBranchIndexes))
            {
                error = "the installed filename branch instruction positions differ";
                return false;
            }
            if (body[8].OpCode != OpCodes.Bgt_S ||
                body[17].OpCode != OpCodes.Br_S ||
                body[23].OpCode != OpCodes.Brfalse_S ||
                body[28].OpCode != OpCodes.Brtrue_S ||
                body[29].OpCode != OpCodes.Leave_S ||
                body[35].OpCode != OpCodes.Brtrue_S ||
                !expectedTargetIndexes.Select((target, index) =>
                    branches[index].BranchTargets.Length == 1 &&
                    instructionOffsets.Contains(branches[index].BranchTargets[0]) &&
                    branches[index].BranchTargets[0] == instructionOffsets[target])
                    .All(matches => matches))
            {
                error = "the installed filename branch opcodes or destinations differ";
                return false;
            }
            if (!IsStringOp(body, 38,
                    "GetNewSlotFilename: too many iterations") ||
                !IsExactMethodOp(body, 39, OpCodes.Call, debugLogError) ||
                body[40].OpCode != OpCodes.Ldnull ||
                body[41].OpCode != OpCodes.Ret)
            {
                error = "the installed filename failure path differs";
                return false;
            }
            if (!IsOp(body, 0, OpCodes.Ldc_I4_0) ||
                !IsOp(body, 1, OpCodes.Stloc_0) ||
                !IsOp(body, 2, OpCodes.Ldloc_0) ||
                !IsOp(body, 3, OpCodes.Dup) ||
                !IsOp(body, 4, OpCodes.Ldc_I4_1) ||
                !IsOp(body, 5, OpCodes.Add) ||
                !IsOp(body, 6, OpCodes.Stloc_0) ||
                !IsOp(body, 7, OpCodes.Ldc_I4) ||
                !Equals(body[7].Operand, 1000) ||
                !IsOp(body, 9, OpCodes.Ldloca_S) ||
                body[9].LocalIndex != 0 ||
                !IsExactMethodOp(body, 10, OpCodes.Call, intToString) ||
                !IsOp(body, 11, OpCodes.Stloc_1) ||
                !IsOp(body, 12, OpCodes.Ldc_I4_0) ||
                !IsOp(body, 13, OpCodes.Stloc_2))
            {
                error = "the installed filename counter/string initialization differs";
                return false;
            }
            if (!IsFieldOp(body, 14, OpCodes.Ldsfld, slots) ||
                !IsExactMethodOp(body, 15, OpCodes.Callvirt, getEnumerator) ||
                !IsOp(body, 16, OpCodes.Stloc_3) ||
                !IsOp(body, 18, OpCodes.Ldloca_S) || body[18].LocalIndex != 3 ||
                !IsExactMethodOp(body, 19, OpCodes.Call, current) ||
                !IsFieldOp(body, 20, OpCodes.Ldfld, slotFilename) ||
                !IsOp(body, 21, OpCodes.Ldloc_1) ||
                !IsExactMethodOp(body, 22, OpCodes.Call, stringEquals) ||
                !IsOp(body, 24, OpCodes.Ldc_I4_1) ||
                !IsOp(body, 25, OpCodes.Stloc_2) ||
                !IsOp(body, 26, OpCodes.Ldloca_S) || body[26].LocalIndex != 3 ||
                !IsExactMethodOp(body, 27, OpCodes.Call, moveNext))
            {
                error = "the installed filename slot enumeration/comparison differs";
                return false;
            }
            if (!IsOp(body, 30, OpCodes.Ldloca_S) || body[30].LocalIndex != 3 ||
                !IsOp(body, 31, OpCodes.Constrained) ||
                !Equals(body[31].Member, enumeratorType) ||
                !IsExactMethodOp(body, 32, OpCodes.Callvirt, dispose) ||
                !IsOp(body, 33, OpCodes.Endfinally) ||
                !IsOp(body, 34, OpCodes.Ldloc_2) ||
                !IsOp(body, 36, OpCodes.Ldloc_1) ||
                !IsOp(body, 37, OpCodes.Ret))
            {
                error = "the installed filename enumerator-finally/return differs";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool IsOp(IList<MemberInstruction> body, int index,
            OpCode opcode) => body != null && index >= 0 && index < body.Count &&
            body[index].OpCode == opcode;

        private static bool IsStringOp(IList<MemberInstruction> body, int index,
            string literal) => IsOp(body, index, OpCodes.Ldstr) &&
            string.Equals(body[index].StringLiteral, literal,
                StringComparison.Ordinal);

        private static bool IsFieldOp(IList<MemberInstruction> body, int index,
            OpCode opcode, FieldInfo field) => IsOp(body, index, opcode) &&
            Equals(body[index].Member, field);

        private static bool IsMethodOp(IList<MemberInstruction> body, int index,
            MethodInfo method) => IsOp(body, index, OpCodes.Call) ||
            IsOp(body, index, OpCodes.Callvirt) ?
                Equals(body[index].Member, method) : false;

        private static bool IsMethodOperand(IList<MemberInstruction> body, int index,
            MethodInfo method) => body != null && index >= 0 && index < body.Count &&
            Equals(body[index].Member, method);

        private static bool IsExactMethodOp(IList<MemberInstruction> body, int index,
            OpCode opcode, MethodInfo method) => IsOp(body, index, opcode) &&
            IsMethodOperand(body, index, method);

        private static bool IsBranchOp(IList<MemberInstruction> body, int index,
            OpCode opcode) => IsOp(body, index, opcode) &&
            body[index].BranchTargets.Length == 1;

        private static bool IsBranchTarget(IList<MemberInstruction> body, int index,
            int instructionOffset) => body != null && index >= 0 && index < body.Count &&
            body[index].BranchTargets.Length == 1 &&
            body[index].BranchTargets[0] == instructionOffset;

        private static bool IsLocalStore(IList<MemberInstruction> body, int index) =>
            body != null && index >= 0 && index < body.Count &&
            (body[index].OpCode.Name.StartsWith("stloc", StringComparison.Ordinal));

        private static bool IsLocalLoad(IList<MemberInstruction> body, int index) =>
            body != null && index >= 0 && index < body.Count &&
            (body[index].OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal));

        private static MethodInfo GetGeneratedMethodByDelegateConstructor(
            IList<MemberInstruction> body, int constructorIndex)
        {
            for (int index = constructorIndex - 1; index >= Math.Max(0,
                     constructorIndex - 4); index--)
                if (body[index].OpCode == OpCodes.Ldftn ||
                    body[index].OpCode == OpCodes.Ldvirtftn)
                    return body[index].Member as MethodInfo;
            return null;
        }

        private static MethodInfo GetExactMethod(Type declaringType, string name,
            params Type[] parameters) => declaringType?.GetMethod(name, NativeMembers,
                null, parameters, null);

        private static ConstructorInfo GetExactConstructor(Type declaringType,
            params Type[] parameters) => declaringType?.GetConstructor(NativeMembers,
                null, parameters, null);

        private static int CountStaticFieldStores(IEnumerable<MemberInstruction> body,
            FieldInfo target) => body.Count(instruction =>
                instruction.OpCode == OpCodes.Stsfld &&
                Equals(instruction.Member, target));

        private static int FindUniqueStaticFieldStore(
            IEnumerable<MemberInstruction> body, FieldInfo field)
        {
            int[] matches = body.Select((instruction, index) =>
                    new { instruction, index })
                .Where(pair => pair.instruction.OpCode == OpCodes.Stsfld &&
                    Equals(pair.instruction.Member, field))
                .Select(pair => pair.index).ToArray();
            return matches.Length == 1 ? matches[0] : -1;
        }

    }
}
