using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Random;

namespace MonsterActionPredictor
{
    [ModInitializerAttribute("Initialize")]
    public class MonsterActionPredictorMod
    {
        private static Harmony _harmony;
        public static Dictionary<Creature, NActionPredictor> Predictors = new Dictionary<Creature, NActionPredictor>();
        private static readonly int PREDICTION_COUNT = 2;
        public static bool EnableDebugLog = true;
        public static float PredictionScale { get; private set; } = 0.6f;
        public static float PredictionOpacity { get; private set; } = 0.5f;
        public static bool EnablePositionDebug { get; private set; }
        public static float PredictionHorizontalOffset { get; private set; }
        
        private static bool _predictionRefreshScheduled;
        private static ICombatState? _scheduledCombatState;
        private static readonly FieldInfo MonsterMoveStateMachineField = typeof(MonsterModel).GetField("_moveStateMachine", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(typeof(MonsterModel).FullName, "_moveStateMachine");

        public static void Log(string message)
        {
            if (EnableDebugLog)
            {
                GD.Print(message);
            }
        }

        public static void Initialize()
        {
            LoadConfig();
            _harmony = new Harmony("MonsterActionPredictor");
            _harmony.PatchAll(Assembly.GetExecutingAssembly());
            GD.Print("Monster Action Predictor mod initialized!");
        }

        private static void LoadConfig()
        {
            var assemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (string.IsNullOrEmpty(assemblyDirectory))
            {
                GD.PrintErr("[MonsterActionPredictor] Could not determine the mod directory; using default display settings.");
                return;
            }

            var configPath = Path.Combine(assemblyDirectory, "MonsterActionPredictor.config.json");
            if (!File.Exists(configPath))
            {
                GD.PrintErr($"[MonsterActionPredictor] Config file not found at {configPath}; using default display settings.");
                return;
            }

            try
            {
                var json = File.ReadAllText(configPath);
                var config = JsonSerializer.Deserialize<PredictorConfig>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });

                if (config == null)
                {
                    GD.PrintErr("[MonsterActionPredictor] Config file is empty; using default display settings.");
                    return;
                }

                PredictionScale = Math.Clamp(config.PredictionScale, 0.1f, 3.0f);
                PredictionOpacity = Math.Clamp(config.PredictionOpacity, 0.0f, 1.0f);
                EnablePositionDebug = config.EnablePositionDebug;
                PredictionHorizontalOffset = Math.Clamp(config.PredictionHorizontalOffset, -1000f, 1000f);
                GD.Print($"[MonsterActionPredictor] Loaded config: scale={PredictionScale}, opacity={PredictionOpacity}, positionDebug={EnablePositionDebug}, horizontalOffset={PredictionHorizontalOffset}");
            }
            catch (Exception e)
            {
                GD.PrintErr($"[MonsterActionPredictor] Failed to read config; using default display settings: {e.Message}");
            }
        }

        public static void UpdatePrediction(Creature creature)
        {
            var combatState = creature?.CombatState;
            if (creature?.Monster == null || combatState == null)
            {
                return;
            }

            RefreshPredictions(combatState, logPredictions: false);
        }

        public static void UnregisterPredictor(Creature creature, NActionPredictor predictor)
        {
            if (creature != null && Predictors.TryGetValue(creature, out var registeredPredictor) && ReferenceEquals(registeredPredictor, predictor))
            {
                Predictors.Remove(creature);
            }
        }

        public static bool HandlePositionDebugInput(NActionPredictor source, InputEvent inputEvent)
        {
            if (!EnablePositionDebug || inputEvent is not InputEventKey { Pressed: true, Echo: false, CtrlPressed: true } keyEvent)
            {
                return false;
            }

            var inputOwner = Predictors.Values.FirstOrDefault(predictor => GodotObject.IsInstanceValid(predictor) && predictor.IsInsideTree());
            if (!ReferenceEquals(source, inputOwner))
            {
                return false;
            }

            int delta = GetPositionDebugDelta(keyEvent.Keycode);
            if (delta == 0)
            {
                delta = GetPositionDebugDelta(keyEvent.PhysicalKeycode);
            }
            if (delta == 0)
            {
                return false;
            }

            PredictionHorizontalOffset = Math.Clamp(PredictionHorizontalOffset + delta, -1000f, 1000f);
            foreach (var predictor in Predictors.Values.ToList())
            {
                if (GodotObject.IsInstanceValid(predictor))
                {
                    predictor.RequestPositionUpdate();
                }
            }

            GD.Print($"[MonsterActionPredictor] Position debug: horizontalOffset={PredictionHorizontalOffset:+0;-0;0}px");
            return true;
        }

        private static int GetPositionDebugDelta(Key key)
        {
            return key switch
            {
                Key.Minus or Key.KpSubtract => -1,
                Key.Plus or Key.Equal or Key.KpAdd => 1,
                _ => 0
            };
        }

        private static void RefreshPredictions(ICombatState combatState, bool logPredictions)
        {
            if (!combatState.Enemies.Any(Predictors.ContainsKey))
            {
                return;
            }

            var predictions = PredictMoves(combatState, PREDICTION_COUNT);
            if (logPredictions)
            {
                LogAllPredictions(combatState, predictions);
            }

            foreach (var creature in combatState.Enemies)
            {
                if (Predictors.TryGetValue(creature, out var predictor) && predictions.TryGetValue(creature, out var moves))
                {
                    predictor.UpdateMoves(moves, creature);
                }
            }
        }

        private static void LogAllPredictions(ICombatState combatState, IReadOnlyDictionary<Creature, List<MoveState>> predictions)
        {
            Log("[MonsterActionPredictor] ========== TURN PREDICTIONS ==========");
            foreach (var creature in combatState.Enemies)
            {
                if (!Predictors.ContainsKey(creature)) continue;

                var monster = creature.Monster;
                if (monster?.MoveStateMachine == null) continue;

                var currentStateField = typeof(MonsterMoveStateMachine).GetField("_currentState", BindingFlags.NonPublic | BindingFlags.Instance);
                var currentState = currentStateField?.GetValue(monster.MoveStateMachine) as MonsterState;

                Log($"[{creature.Name}][{creature.SlotName}] === CURRENT TURN ===");
                if (currentState is MoveState currentMove)
                {
                    Log($"[{creature.Name}][{creature.SlotName}]   Move: {currentMove.Id}");
                    if (currentMove.Intents != null)
                    {
                        foreach (var intent in currentMove.Intents)
                        {
                            Log($"[{creature.Name}][{creature.SlotName}]     {GetIntentDetails(intent, creature, 0)}");
                        }
                    }
                }

                var moves = predictions.TryGetValue(creature, out var predictedMoves)
                    ? predictedMoves
                    : new List<MoveState>();
                Log($"[{creature.Name}][{creature.SlotName}] === FUTURE ({moves.Count} turns) ===");
                
                int accumulatedStrength = GetBuffAmount(monster);
                for (int i = 0; i < moves.Count; i++)
                {
                    var move = moves[i];
                    Log($"[{creature.Name}][{creature.SlotName}]   Turn+{i + 1}: {move?.Id ?? "null"} (Strength: +{accumulatedStrength})");
                    if (move?.Intents != null)
                    {
                        foreach (var intent in move.Intents)
                        {
                            Log($"[{creature.Name}][{creature.SlotName}]     {GetIntentDetails(intent, creature, accumulatedStrength)}");
                            if (intent is BuffIntent)
                            {
                                accumulatedStrength += GetBuffAmount(monster);
                            }
                        }
                    }
                }
            }
            Log($"[MonsterActionPredictor] ========== END PREDICTIONS ==========");
        }

        public static int GetBuffAmount(MonsterModel monster)
        {
            if (monster == null) return 0;

            var monsterType = monster.GetType();
            var buffAmtField = monsterType.GetField("_buffAmt", BindingFlags.NonPublic | BindingFlags.Static);
            if (buffAmtField != null)
            {
                var value = buffAmtField.GetValue(null);
                if (value is int intVal)
                {
                    return intVal;
                }
            }
            return 0;
        }

        private static string GetIntentDetails(AbstractIntent intent, Creature owner, int strengthBonus)
        {
            if (intent == null) return "null";

            var type = intent.GetType().Name;
            var intentType = intent.IntentType;
            if (intent is AttackIntent attackIntent)
            {
                var baseDamage = attackIntent.DamageCalc?.Invoke() ?? 0;
                var repeats = attackIntent.Repeats;
                var modifiedBaseDamage = (int)baseDamage + strengthBonus;
                var totalDamage = modifiedBaseDamage * Math.Max(1, repeats);
                return $"{type}(IntentType={intentType}, BaseDamage={(int)baseDamage}, ModifiedBaseDamage={modifiedBaseDamage}, Repeats={repeats}, TotalDamage={totalDamage})";
            }

            if (intent is StatusIntent statusIntent)
            {
                return $"{type}(IntentType={intentType}, CardCount={statusIntent.CardCount})";
            }

            if (intent is DebuffIntent debuffIntent)
            {
                var strongField = typeof(DebuffIntent).GetField("_strong", BindingFlags.NonPublic | BindingFlags.Instance);
                var isStrong = strongField?.GetValue(debuffIntent) as bool? ?? false;
                return $"{type}(IntentType={intentType}, IsStrong={isStrong})";
            }

            if (intent is BuffIntent)
            {
                var buffInfo = GetBuffInfo(owner);
                if (buffInfo != null)
                {
                    return $"{type}(IntentType={intentType}, {buffInfo})";
                }
            }

            return $"{type}(IntentType={intentType})";
        }

        private static string GetBuffInfo(Creature creature)
        {
            var monster = creature.Monster;
            if (monster == null) return null;

            var monsterType = monster.GetType();
            
            var buffAmtField = monsterType.GetField("_buffAmt", BindingFlags.NonPublic | BindingFlags.Static);
            if (buffAmtField != null)
            {
                var value = buffAmtField.GetValue(null);
                if (value != null)
                {
                    return $"BuffAmt={value}";
                }
            }

            return null;
        }

        private static Dictionary<Creature, List<MoveState>> PredictMoves(ICombatState combatState, int count)
        {
            var predictions = new Dictionary<Creature, List<MoveState>>();

            try
            {
                var monsters = combatState.Enemies
                    .Where(creature => creature.Monster?.MoveStateMachine != null)
                    .ToList();
                if (monsters.Count == 0)
                {
                    return predictions;
                }

                var targets = combatState.PlayerCreatures;
                var rng = new Rng(combatState.RunState.Rng.MonsterAi.ToSerializable());
                var clonedMachines = new Dictionary<Creature, MonsterMoveStateMachine>();
                var currentStateField = typeof(MonsterMoveStateMachine).GetField("_currentState", BindingFlags.NonPublic | BindingFlags.Instance);

                foreach (var creature in monsters)
                {
                    predictions[creature] = new List<MoveState>();
                    var machine = creature.Monster?.MoveStateMachine;
                    if (machine == null)
                    {
                        continue;
                    }

                    var currentState = currentStateField?.GetValue(machine) as MonsterState;
                    if (currentState?.Id == "STUNNED")
                    {
                        continue;
                    }

                    var clonedMachine = CloneStateMachine(machine);
                    SetPerformedFirstMove(clonedMachine, true);
                    clonedMachines[creature] = clonedMachine;
                }

                for (int i = 0; i < count; i++)
                {
                    foreach (var creature in monsters)
                    {
                        if (!clonedMachines.TryGetValue(creature, out var clonedMachine))
                        {
                            continue;
                        }

                        var nextMove = RollPredictedMove(clonedMachine, targets, creature, rng);
                        predictions[creature].Add(nextMove);

                        if (nextMove.MustPerformOnceBeforeTransitioning)
                        {
                            var performedAtLeastOnceField = typeof(MoveState).GetField("_performedAtLeastOnce", BindingFlags.NonPublic | BindingFlags.Instance);
                            performedAtLeastOnceField?.SetValue(nextMove, true);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                GD.PrintErr("[MonsterActionPredictor] Error predicting moves: " + e.Message);
            }
            return predictions;
        }

        private static MoveState RollPredictedMove(MonsterMoveStateMachine clonedMachine, IEnumerable<Creature> targets, Creature creature, Rng rng)
        {
            var monster = creature.Monster ?? throw new InvalidOperationException("Cannot predict a move for a creature without a monster model.");
            var originalMachine = MonsterMoveStateMachineField.GetValue(monster);
            try
            {
                // RandomBranchState consults owner.Monster.MoveStateMachine.StateLog.
                // Point it at the clone only for the duration of this synchronous simulation.
                MonsterMoveStateMachineField.SetValue(monster, clonedMachine);
                return clonedMachine.RollMove(targets, creature, rng);
            }
            finally
            {
                MonsterMoveStateMachineField.SetValue(monster, originalMachine);
            }
        }

        private static void SetPerformedFirstMove(MonsterMoveStateMachine machine, bool value)
        {
            var performedFirstMoveField = typeof(MonsterMoveStateMachine).GetField("_performedFirstMove", BindingFlags.NonPublic | BindingFlags.Instance);
            performedFirstMoveField?.SetValue(machine, value);
        }

        private static T ShallowClone<T>(T original)
        {
            var method = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);
            return (T)method.Invoke(original, null);
        }

        private static MonsterMoveStateMachine CloneStateMachine(MonsterMoveStateMachine original)
        {
            var clonedStatesList = new List<MonsterState>();
            
            foreach (var originalState in original.States.Values)
            {
                var clonedState = ShallowClone(originalState);
                clonedStatesList.Add(clonedState);
            }

            var initialStateField = typeof(MonsterMoveStateMachine).GetField("_initialState", BindingFlags.NonPublic | BindingFlags.Instance);
            var originalInitialState = (MonsterState)initialStateField.GetValue(original);
            MonsterState clonedInitialState = clonedStatesList.First(s => s.Id == originalInitialState.Id);

            var ctor = typeof(MonsterMoveStateMachine).GetConstructor(new[] { typeof(IEnumerable<MonsterState>), typeof(MonsterState) });
            var clone = (MonsterMoveStateMachine)ctor.Invoke(new object[] { clonedStatesList, clonedInitialState });

            clone.StateLog.Clear();
            foreach (var originalLoggedState in original.StateLog)
            {
                if (clone.States.TryGetValue(originalLoggedState.Id, out var clonedLoggedState))
                {
                    clone.StateLog.Add(clonedLoggedState);
                }
            }

            var currentStateField = typeof(MonsterMoveStateMachine).GetField("_currentState", BindingFlags.NonPublic | BindingFlags.Instance);
            var originalCurrentState = (MonsterState)currentStateField.GetValue(original);
            MonsterState clonedCurrentState = clone.States[originalCurrentState.Id];
            currentStateField.SetValue(clone, clonedCurrentState);

            var performedFirstMoveField = typeof(MonsterMoveStateMachine).GetField("_performedFirstMove", BindingFlags.NonPublic | BindingFlags.Instance);
            var performedFirstMove = (bool)performedFirstMoveField.GetValue(original);
            performedFirstMoveField.SetValue(clone, performedFirstMove);

            foreach (var state in clone.States.Values)
            {
                if (state is MoveState moveState && moveState.FollowUpStateId != null)
                {
                    if (clone.States.TryGetValue(moveState.FollowUpStateId, out var followUpState))
                    {
                        var followUpStateProperty = typeof(MoveState).GetProperty("FollowUpState");
                        followUpStateProperty.SetValue(moveState, followUpState);
                    }
                }
            }

            return clone;
        }

        private static void SchedulePredictionRefresh(MonsterModel monster)
        {
            var combatState = monster.Creature.CombatState;
            if (combatState == null)
            {
                return;
            }

            _scheduledCombatState = combatState;
            if (_predictionRefreshScheduled)
            {
                return;
            }

            _predictionRefreshScheduled = true;
            Callable.From(FlushScheduledPredictions).CallDeferred();
        }

        private static void FlushScheduledPredictions()
        {
            _predictionRefreshScheduled = false;
            var combatState = _scheduledCombatState;
            _scheduledCombatState = null;
            if (combatState != null)
            {
                RefreshPredictions(combatState, logPredictions: true);
            }
        }

        [HarmonyPatch(typeof(NCreature), nameof(NCreature._Ready))]
        public class PatchNCreatureReady
        {
            public static void Postfix(NCreature __instance)
            {
                if (__instance.Entity.IsEnemy && __instance.Entity.Monster != null)
                {
                    var predictor = new NActionPredictor();
                    predictor.AssociatedCreature = __instance.Entity;
                    predictor.AssociatedNode = __instance;
                    __instance.AddChild(predictor);
                    predictor.Visible = true;
                    Predictors[__instance.Entity] = predictor;
                    Log($"[MonsterActionPredictor] Created predictor for [{__instance.Entity.Name}][{__instance.Entity.SlotName}], total: {Predictors.Count}");
                }
            }
        }

        [HarmonyPatch(typeof(MonsterModel), nameof(MonsterModel.RollMove))]
        public class PatchMonsterRollMove
        {
            public static void Postfix(MonsterModel __instance)
            {
                SchedulePredictionRefresh(__instance);
            }
        }
    }

    public partial class NActionPredictor : Control
    {
        private VBoxContainer _verticalContainer = null!;
        private List<HBoxContainer> _rowContainers = new List<HBoxContainer>();
        private SceneTreeTimer? _updateTimer;
        private NHealthBar? _healthBar;
        private bool _positionUpdateScheduled;

        private const float ViewportPadding = 16f;
        private const float DefaultHorizontalOffset = 18f;

        public Creature AssociatedCreature { get; set; } = null!;
        public NCreature AssociatedNode { get; set; } = null!;

        public override void _Ready()
        {
            ZIndex = 999;
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
            SizeFlagsVertical = SizeFlags.ShrinkCenter;

            _verticalContainer = new VBoxContainer();
            _verticalContainer.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
            _verticalContainer.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            AddChild(_verticalContainer);
            var stateDisplay = AssociatedNode.GetNodeOrNull<NCreatureStateDisplay>("%HealthBar");
            _healthBar = stateDisplay?.GetNodeOrNull<NHealthBar>("%HealthBar");
            Visible = true;
            QueueAdaptivePositionUpdate();
        }

        public override void _EnterTree()
        {
            if (CombatManager.Instance?.StateTracker != null)
                CombatManager.Instance.StateTracker.CombatStateChanged += OnCombatStateChanged;
            GetViewport()?.Connect(Viewport.SignalName.SizeChanged, Callable.From(QueueAdaptivePositionUpdate));
        }

        public override void _Input(InputEvent inputEvent)
        {
            if (MonsterActionPredictorMod.HandlePositionDebugInput(this, inputEvent))
            {
                GetViewport()?.SetInputAsHandled();
            }
        }

        public override void _ExitTree()
        {
            if (CombatManager.Instance?.StateTracker != null)
                CombatManager.Instance.StateTracker.CombatStateChanged -= OnCombatStateChanged;
            _updateTimer?.Dispose();
            MonsterActionPredictorMod.UnregisterPredictor(AssociatedCreature, this);
        }

        private void OnCombatStateChanged(CombatState _)
        {
            _updateTimer?.Dispose();
            _updateTimer = GetTree().CreateTimer(1.0f);
            _updateTimer.Timeout += () =>
            {
                if (IsInstanceValid(this) && AssociatedCreature != null)
                {
                    MonsterActionPredictorMod.UpdatePrediction(AssociatedCreature);
                }
            };
        }

        public void UpdateMoves(List<MoveState> moves, Creature creature)
        {
            if (!IsInstanceValid(this)) return;

            try
            {
                var targets = creature.CombatState?.PlayerCreatures ?? Array.Empty<Creature>();
                int accumulatedStrength = GetInitialStrengthBonus(creature);

                int rowIndex = 0;
                for (; rowIndex < moves.Count; rowIndex++)
                {
                    HBoxContainer row;
                    if (rowIndex < _rowContainers.Count)
                        row = _rowContainers[rowIndex];
                    else
                    {
                        row = new HBoxContainer();
                        row.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
                        row.SizeFlagsVertical = SizeFlags.ShrinkCenter;
                        _verticalContainer.AddChild(row);
                        _rowContainers.Add(row);
                    }

                    var move = moves[rowIndex];
                    var intents = move.Intents ?? new List<AbstractIntent>();

                    int intentIndex = 0;
                    for (; intentIndex < intents.Count; intentIndex++)
                    {
                        NIntent intentNode;
                        if (intentIndex < row.GetChildCount())
                            intentNode = row.GetChild<NIntent>(intentIndex);
                        else
                        {
                            intentNode = NIntent.Create(0f);
                            if (intentNode == null) continue;
                            row.AddChild(intentNode);
                        }

                        intentNode.Modulate = new Color(0.7f, 0.7f, 0.8f, MonsterActionPredictorMod.PredictionOpacity);
                        intentNode.Scale = Vector2.One * MonsterActionPredictorMod.PredictionScale;

                        var originalIntent = intents[intentIndex];
                        AbstractIntent displayIntent = originalIntent;
                        
                        if (accumulatedStrength > 0)
                        {
                            if (originalIntent is SingleAttackIntent singleAttackIntent)
                            {
                                displayIntent = new ModifiedSingleAttackIntent(singleAttackIntent, accumulatedStrength);
                            }
                            else if (originalIntent is MultiAttackIntent multiAttackIntent)
                            {
                                displayIntent = new ModifiedMultiAttackIntent(multiAttackIntent, accumulatedStrength);
                            }
                        }

                        intentNode.UpdateIntent(displayIntent, targets, creature);

                        if (originalIntent is BuffIntent)
                        {
                            accumulatedStrength += MonsterActionPredictorMod.GetBuffAmount(creature.Monster);
                        }
                    }

                    while (row.GetChildCount() > intents.Count)
                    {
                        var extra = row.GetChild(row.GetChildCount() - 1);
                        row.RemoveChild(extra);
                        extra.QueueFree();
                    }
                }

                while (_verticalContainer.GetChildCount() > moves.Count)
                {
                    var extraRow = _verticalContainer.GetChild(_verticalContainer.GetChildCount() - 1);
                    _verticalContainer.RemoveChild(extraRow);
                    extraRow.QueueFree();
                    _rowContainers.RemoveAt(_rowContainers.Count - 1);
                }

                QueueAdaptivePositionUpdate();
            }
            catch (Exception e)
            {
                GD.PrintErr("[MonsterActionPredictor] Error in UpdateMoves: " + e.Message);
            }
        }

        private void QueueAdaptivePositionUpdate()
        {
            if (_positionUpdateScheduled || !IsInsideTree())
            {
                return;
            }

            _positionUpdateScheduled = true;
            Callable.From(UpdateAdaptivePosition).CallDeferred();
        }

        public void RequestPositionUpdate()
        {
            QueueAdaptivePositionUpdate();
        }

        private void UpdateAdaptivePosition()
        {
            _positionUpdateScheduled = false;
            if (!IsInstanceValid(this) || !IsInstanceValid(AssociatedNode) || !IsInstanceValid(AssociatedNode.Hitbox) || !IsInstanceValid(_healthBar?.HpBarContainer) || !IsInstanceValid(_verticalContainer))
            {
                return;
            }

            var viewport = GetViewport();
            if (viewport == null)
            {
                return;
            }

            var creatureBounds = AssociatedNode.Hitbox.GetGlobalRect();
            var healthBarBounds = _healthBar!.HpBarContainer.GetGlobalRect();
            var contentBounds = _verticalContainer.GetGlobalRect();
            var contentSize = contentBounds.Size;
            if (contentSize.X <= 0f || contentSize.Y <= 0f)
            {
                return;
            }

            var viewportRect = viewport.GetVisibleRect();
            float safeTop = viewportRect.Position.Y + ViewportPadding;
            float safeBottom = viewportRect.End.Y - ViewportPadding;

            float targetX = healthBarBounds.End.X - contentSize.X + DefaultHorizontalOffset + MonsterActionPredictorMod.PredictionHorizontalOffset;

            float targetY = creatureBounds.Position.Y + (creatureBounds.Size.Y - contentSize.Y) * 0.5f;
            float maxY = Math.Max(safeTop, safeBottom - contentSize.Y);
            targetY = Mathf.Clamp(targetY, safeTop, maxY);

            GlobalPosition = new Vector2(targetX, targetY);
        }

        private new bool IsInstanceValid(GodotObject? obj) => obj != null && GodotObject.IsInstanceValid(obj);

        private int GetInitialStrengthBonus(Creature creature)
        {
            var monster = creature.Monster;
            if (monster?.MoveStateMachine == null) return 0;

            var currentStateField = typeof(MonsterMoveStateMachine).GetField("_currentState", BindingFlags.NonPublic | BindingFlags.Instance);
            var currentState = currentStateField?.GetValue(monster.MoveStateMachine) as MonsterState;

            if (currentState is MoveState currentMove && currentMove.Intents != null)
            {
                foreach (var intent in currentMove.Intents)
                {
                    if (intent is BuffIntent)
                    {
                        var buffAmount = MonsterActionPredictorMod.GetBuffAmount(monster);
                        var currentStrength = creature.GetPowerAmount<StrengthPower>();
                        
                        if (currentStrength > 0)
                        {
                            return 0;
                        }
                        return buffAmount;
                    }
                }
            }
            return 0;
        }
    }

    public sealed class PredictorConfig
    {
        public float PredictionScale { get; set; } = 0.6f;
        public float PredictionOpacity { get; set; } = 0.5f;
        public bool EnablePositionDebug { get; set; }
        public float PredictionHorizontalOffset { get; set; }
    }

    public class ModifiedSingleAttackIntent : SingleAttackIntent
    {
        private readonly SingleAttackIntent _original;
        private readonly int _strengthBonus;

        public ModifiedSingleAttackIntent(SingleAttackIntent original, int strengthBonus)
            : base((int)(original.DamageCalc?.Invoke() ?? 0) + strengthBonus)
        {
            _original = original;
            _strengthBonus = strengthBonus;
        }

        public override int GetTotalDamage(IEnumerable<Creature> targets, Creature owner)
        {
            var baseDamage = _original.DamageCalc?.Invoke() ?? 0;
            var modifiedDamage = (int)baseDamage + _strengthBonus;
            return modifiedDamage;
        }
    }

    public class ModifiedMultiAttackIntent : MultiAttackIntent
    {
        private readonly MultiAttackIntent _original;
        private readonly int _strengthBonus;

        public ModifiedMultiAttackIntent(MultiAttackIntent original, int strengthBonus)
            : base((int)(original.DamageCalc?.Invoke() ?? 0) + strengthBonus, original.Repeats)
        {
            _original = original;
            _strengthBonus = strengthBonus;
        }

        public override int Repeats => _original.Repeats;

        public override int GetTotalDamage(IEnumerable<Creature> targets, Creature owner)
        {
            var baseDamage = _original.DamageCalc?.Invoke() ?? 0;
            var modifiedDamage = (int)baseDamage + _strengthBonus;
            return modifiedDamage * Math.Max(1, Repeats);
        }
    }
}
