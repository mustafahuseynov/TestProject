using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Headless verification of the line-infantry volley mechanic. Builds small ECS worlds, drives the
/// real combat systems, and checks the acceptance scenarios (conditions, volleys, targeting,
/// casualties, reinforcement, bidirectional fire and edge cases). Run from the menu or with
/// <c>-executeMethod CombatVerification.Run</c>.
/// </summary>
public static class CombatVerification
{
    private const float DeltaTime = 0.05f;
    private static int failures;

    [MenuItem("Tools/Combat/Run Headless Verification")]
    public static void RunMenu()
    {
        Run();
    }

    public static void Run()
    {
        failures = 0;
        Debug.Log("[CombatVerify] starting");

        try
        {
            RunVolleyCasualtyScenario();
            RunDeploymentScenario();
            RunOutOfRangeScenario();
            RunMovingScenario();
            RunInterruptedVolleyScenario();
            RunLineOfSightScenario();
            RunTargetDestroyedScenario();
            RunAccuracyScenario();
            RunReorganizationPureScenario();
            RunReorganizationEcsScenario();
            RunReloadDuringReorganizationScenario();
            RunReloadContinuesWhileMovingScenario();
            RunOneUnreadySoldierScenario();
            RunIndependentFireDuringReorganizationScenario();
            RunWipeResetsCombatScenario();
            RunMovementTimeoutScenario();
            RunStaleMoveLockScenario();
        }
        catch (System.Exception exception)
        {
            failures++;
            Debug.LogException(exception);
        }

        Debug.Log($"[CombatVerify] finished, failures={failures}");

        if (Application.isBatchMode)
            EditorApplication.Exit(failures == 0 ? 0 : 1);
        else if (failures > 0)
            Debug.LogError($"Combat verification failed with {failures} failure(s).");
        else
            Debug.Log("Combat verification passed.");
    }

    private static void RunVolleyCasualtyScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            columns: 3,
            rows: 2,
            range: 20f,
            accuracy: 1f,
            mode: GameMode.Battle);

        try
        {
            Tick(world, ref elapsed);

            FormationCombat attackerCombat = GetCombat(world, attacker);
            FormationCombat defenderCombat = GetCombat(world, defender);

            Check(attackerCombat.Phase == VolleyPhase.Firing && attackerCombat.VolleyId == 1,
                "stationary in-range formation starts a volley");
            Check(defenderCombat.Phase == VolleyPhase.Firing && defenderCombat.VolleyId == 1,
                "enemy formation fires back in the same cycle");
            Check(CountParticipating(world, attacker) == 3,
                "only the first rank participates");
            Check(CountRow0(world, attacker) == 3 && CountRow1(world, attacker) == 3,
                "second rank is not drawn into the volley");

            TickN(world, ref elapsed, 4);

            Check(CountSoldiers(world, attacker) == 3 && CountSoldiers(world, defender) == 3,
                "every successfully hit soldier dies on both sides");

            // Survivors keep their own fire/reload cycle instead of waiting for the formation.
            TickN(world, ref elapsed, 12);
            Check(GetCombat(world, attacker).VolleyId > 1,
                "survivors keep firing while the formation reorganizes");

            TickN(world, ref elapsed, 60);

            Check(CountSoldiers(world, attacker) == 0,
                "a formation with no back ranks is eliminated cleanly");
            Check(GetCombat(world, attacker).Phase == VolleyPhase.Ready,
                "eliminated formation resets to Ready");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunDeploymentScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            mode: GameMode.Deployment);

        try
        {
            TickN(world, ref elapsed, 10);
            Check(CountSoldiers(world, attacker) == 6 && CountSoldiers(world, defender) == 6,
                "deployment mode never inflicts casualties");
            Check(CountParticipating(world, attacker) == 0,
                "deployment mode never assigns volley participants");
            Check(GetCombat(world, attacker).VolleyId == 0,
                "deployment mode never starts a volley");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunOutOfRangeScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out _,
            out double elapsed,
            range: 1f,
            mode: GameMode.Battle);

        try
        {
            TickN(world, ref elapsed, 10);
            Check(GetCombat(world, attacker).VolleyId == 0,
                "out-of-range enemy blocks the volley");
            Check(CountSoldiers(world, attacker) == 6,
                "out-of-range volley deals no damage");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunMovingScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            accuracy: 0f,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, defender, false);
            Entity movingSoldier = FindRow0Soldier(world, attacker);
            world.EntityManager.SetComponentEnabled<SoldierMoving>(movingSoldier, true);

            Tick(world, ref elapsed);
            Check(GetCombat(world, attacker).Phase == VolleyPhase.Firing,
                "a moving soldier does not block the formation's volley");
            Check(CountParticipating(world, attacker) == 2,
                "only stationary soldiers are recruited for the volley");

            world.EntityManager.SetComponentEnabled<SoldierMoving>(movingSoldier, false);
            Check(TickUntilParticipates(world, ref elapsed, movingSoldier, 40),
                "a soldier who stops becomes eligible again as soon as he is loaded");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunInterruptedVolleyScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, defender, false);
            Tick(world, ref elapsed);
            Check(GetCombat(world, attacker).Phase == VolleyPhase.Firing,
                "volley started before the movement interrupt");

            Entity movingSoldier = FindParticipatingSoldier(world, attacker);
            world.EntityManager.SetComponentEnabled<SoldierMoving>(movingSoldier, true);
            TickN(world, ref elapsed, 4);

            Check(CountSoldiers(world, defender) == 4,
                "a moving participant is skipped without cancelling the volley");
            Check(CountSoldiers(world, attacker) == 6,
                "the stationary shooters still deal damage");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunLineOfSightScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            mode: GameMode.Battle,
            lineOfSight: 0,
            unitBlocking: 1,
            unitBlockerRadius: 0.6f);

        try
        {
            SetRanged(world, defender, false);
            AddSoldier(world, attacker, new float3(-1f, 0f, 5f), 5, 100);

            Tick(world, ref elapsed);

            int participants = CountParticipating(world, attacker);
            Check(participants > 0 && participants < 3,
                "a soldier blocking one line of fire skips only that shooter");
            Check(GetCombat(world, attacker).VolleyId == 1,
                "formation still fires when at least one shooter has line of sight");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunTargetDestroyedScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, defender, false);
            Tick(world, ref elapsed);

            Entity doomedTarget = FindRow0Soldier(world, defender);
            Check(doomedTarget != Entity.Null, "found a front-rank target to destroy");
            if (doomedTarget != Entity.Null)
                world.EntityManager.DestroyEntity(doomedTarget);

            TickN(world, ref elapsed, 3);

            int defenderCount = CountSoldiers(world, defender);
            int attackerCount = CountSoldiers(world, attacker);
            Check(defenderCount == 3,
                $"a target destroyed before release is skipped without errors (defender={defenderCount}, attacker={attackerCount})");
            Check(attackerCount == 6,
                "the attacker is unaffected by the invalid target");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunAccuracyScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out _,
            out double elapsed,
            accuracy: 0f,
            mode: GameMode.Battle);

        try
        {
            TickN(world, ref elapsed, 12);
            Check(CountSoldiers(world, attacker) == 6,
                "zero accuracy volleys deal no casualties");
            Check(GetCombat(world, attacker).VolleyId > 1,
                "volleys keep cycling when the accuracy roll misses");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunReorganizationPureScenario()
    {
        var scratch = new FormationReorganizationScratch();
        try
        {
            RunPureCase(ref scratch, 20, 10, new[] { 5 }, "single front-rank casualty", 4);
            RunPureCase(ref scratch, 20, 10, new[] { 5, 12 }, "two front-rank casualties", 8);
            RunPureCase(ref scratch, 20, 10, new[] { 5, 47 }, "casualties across ranks", 8);
            RunPureCase(ref scratch, 20, 10, new[] { 0, 1, 2, 3, 4 }, "five front-rank casualties", 16);
            RunPureCase(ref scratch, 20, 10, System.Array.Empty<int>(), "no casualties", 0);
            RunCoherentCase(ref scratch);
            RunRaggedEdgeCase(ref scratch);
            RunHeavyCasualtyCase(ref scratch);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    private static void RunPureCase(
        ref FormationReorganizationScratch scratch,
        int width,
        int rows,
        int[] deadSlots,
        string label,
        int maxMovers)
    {
        int slotCount = width * rows;
        var alive = new System.Collections.Generic.List<int>(slotCount - deadSlots.Length);
        for (int i = 0; i < slotCount; i++)
        {
            if (System.Array.IndexOf(deadSlots, i) < 0)
                alive.Add(i);
        }

        var grid = new NativeArray<float3>(slotCount, Allocator.Temp);
        var positions = new NativeArray<float3>(alive.Count, Allocator.Temp);
        var canMove = new NativeArray<byte>(alive.Count, Allocator.Temp);
        var current = new NativeArray<int>(alive.Count, Allocator.Temp);
        int movers;
        bool valid;
        bool ordered;
        string error;

        try
        {
            for (int i = 0; i < slotCount; i++)
                grid[i] = new float3(i % width, 0f, i / width);

            for (int i = 0; i < alive.Count; i++)
            {
                current[i] = alive[i];
                positions[i] = grid[alive[i]];
                canMove[i] = 1;
            }

            movers = FormationReorganization.Solve(
                current, positions, canMove, width, grid, FormationReorganizationTuning.Default, ref scratch);

            valid = FormationReorganization.Validate(
                scratch.TargetSlot.GetSubArray(0, alive.Count), width, slotCount, out error);
            ordered = FormationReorganization.ValidateOrderPreserved(
                current, scratch.TargetSlot.GetSubArray(0, alive.Count), width, out error);
        }
        finally
        {
            grid.Dispose();
            positions.Dispose();
            canMove.Dispose();
            current.Dispose();
        }

        Check(valid, $"{label}: every slot is distinct and inside the grid ({error ?? "ok"})");
        Check(ordered, $"{label}: soldiers staying in a rank do not cross ({error ?? "ok"})");
        Check(movers <= maxMovers, $"{label}: movement stays local ({movers} movers, expected <= {maxMovers})");

        for (int i = 0; i < alive.Count; i++)
        {
            int target = scratch.TargetSlot[i];
            if (target < 0 || target >= slotCount)
            {
                Check(false, $"{label}: target slot outside the grid");
                break;
            }

            int rowDelta = math.abs(target / width - alive[i] / width);
            int columnDelta = math.abs(target % width - alive[i] % width);
            if (rowDelta + columnDelta > 4)
            {
                Check(false, $"{label}: a soldier was moved across the formation");
                break;
            }
        }

        if (deadSlots.Length == 1)
        {
            int dead = deadSlots[0];
            int behind = alive.IndexOf(dead + width);
            Check(behind >= 0 && scratch.TargetSlot[behind] != dead,
                $"{label}: the man directly behind does not fill the exact same column");

            int filler = -1;
            for (int i = 0; i < alive.Count; i++)
            {
                if (scratch.TargetSlot[i] == dead)
                {
                    filler = i;
                    break;
                }
            }

            Check(filler >= 0 &&
                  alive[filler] / width == dead / width &&
                  math.abs(alive[filler] % width - dead % width) == 1,
                $"{label}: a lateral neighbour closes the gap");

            bool frontContinuous = true;
            for (int column = 0; column < width && frontContinuous; column++)
            {
                bool occupied = false;
                for (int i = 0; i < alive.Count; i++)
                {
                    if (scratch.TargetSlot[i] == column)
                    {
                        occupied = true;
                        break;
                    }
                }

                frontContinuous = occupied;
            }

            Check(frontContinuous, $"{label}: the front rank stays continuous");
        }
    }

    private static void RunCoherentCase(ref FormationReorganizationScratch scratch)
    {
        const int width = 20;
        const int rows = 10;
        int slotCount = width * rows;

        var grid = new NativeArray<float3>(slotCount, Allocator.Temp);
        var positions = new NativeArray<float3>(slotCount, Allocator.Temp);
        var canMove = new NativeArray<byte>(slotCount, Allocator.Temp);
        var current = new NativeArray<int>(slotCount, Allocator.Temp);
        int movers;

        try
        {
            for (int i = 0; i < slotCount; i++)
            {
                grid[i] = new float3(i % width, 0f, i / width);
                current[i] = i;
                positions[i] = grid[i];
                canMove[i] = 1;
            }

            movers = FormationReorganization.Solve(
                current, positions, canMove, width, grid, FormationReorganizationTuning.Default, ref scratch);
        }
        finally
        {
            grid.Dispose();
            positions.Dispose();
            canMove.Dispose();
            current.Dispose();
        }

        Check(movers == 0, "a coherent formation does not move at all");
    }

    /// <summary>The half-filled last row of a worn formation is the edge of the line, not a gap.</summary>
    private static void RunRaggedEdgeCase(ref FormationReorganizationScratch scratch)
    {
        const int width = 10;
        const int rows = 10;
        const int aliveCount = 45;
        int slotCount = width * rows;

        var grid = new NativeArray<float3>(slotCount, Allocator.Temp);
        var positions = new NativeArray<float3>(aliveCount, Allocator.Temp);
        var canMove = new NativeArray<byte>(aliveCount, Allocator.Temp);
        var current = new NativeArray<int>(aliveCount, Allocator.Temp);
        int movers;

        try
        {
            for (int i = 0; i < slotCount; i++)
                grid[i] = new float3(i % width, 0f, i / width);

            for (int i = 0; i < aliveCount; i++)
            {
                current[i] = i;
                positions[i] = grid[i];
                canMove[i] = 1;
            }

            movers = FormationReorganization.Solve(
                current, positions, canMove, width, grid, FormationReorganizationTuning.Default, ref scratch);
        }
        finally
        {
            grid.Dispose();
            positions.Dispose();
            canMove.Dispose();
            current.Dispose();
        }

        Check(movers == 0, "the ragged trailing edge of the line is left alone");
    }

    private static void RunHeavyCasualtyCase(ref FormationReorganizationScratch scratch)
    {
        const int width = 10;
        const int rows = 10;
        int slotCount = width * rows;

        var alive = new System.Collections.Generic.List<int>(slotCount);
        for (int i = 0; i < slotCount; i++)
        {
            if (i % 3 != 0)
                alive.Add(i);
        }

        var grid = new NativeArray<float3>(slotCount, Allocator.Temp);
        var positions = new NativeArray<float3>(alive.Count, Allocator.Temp);
        var canMove = new NativeArray<byte>(alive.Count, Allocator.Temp);
        var current = new NativeArray<int>(alive.Count, Allocator.Temp);
        int movers;
        bool valid;
        bool ordered;
        string error;

        try
        {
            for (int i = 0; i < slotCount; i++)
                grid[i] = new float3(i % width, 0f, i / width);

            for (int i = 0; i < alive.Count; i++)
            {
                current[i] = alive[i];
                positions[i] = grid[alive[i]];
                canMove[i] = 1;
            }

            movers = FormationReorganization.Solve(
                current, positions, canMove, width, grid, FormationReorganizationTuning.Default, ref scratch);

            valid = FormationReorganization.Validate(
                scratch.TargetSlot.GetSubArray(0, alive.Count), width, slotCount, out error);
            ordered = FormationReorganization.ValidateOrderPreserved(
                current, scratch.TargetSlot.GetSubArray(0, alive.Count), width, out error);
        }
        finally
        {
            grid.Dispose();
            positions.Dispose();
            canMove.Dispose();
            current.Dispose();
        }

        Check(valid, $"heavy casualties: the formation stays structurally valid ({error ?? "ok"})");
        Check(ordered, $"heavy casualties: ranks do not cross ({error ?? "ok"})");
        Check(movers <= alive.Count,
            $"heavy casualties: every movement stays bounded ({movers} movers for {alive.Count} men)");
    }

    private static void RunReorganizationEcsScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            columns: 3,
            rows: 3,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, attacker, false);
            SetRanged(world, defender, false);

            Entity behindFirstGap = FindSoldierAtSlot(world, attacker, 3);
            Entity lateralNeighbour = FindSoldierAtSlot(world, attacker, 1);

            bool injected = InjectCasualty(world, attacker, 0, 0);
            injected &= InjectCasualty(world, attacker, 2, 0);
            injected &= InjectCasualty(world, attacker, 4, 1);
            Check(injected, "reorganization: casualties were queued");
            Tick(world, ref elapsed);

            int remaining = CountSoldiers(world, attacker);
            Check(remaining == 6,
                $"reorganization: three deaths leave six men (remaining={remaining})");

            // The cooldown delays the close-up so a small loss can stay open for a moment.
            TickN(world, ref elapsed, 10);
            Check(CountMoving(world, attacker) > 0,
                "reorganization: nearby men walk into the gaps");
            Check(HasValidRoster(world, attacker, 3),
                "reorganization: the roster stays valid with no shared slots");
            Check(CountRow0(world, attacker) == 3,
                $"reorganization: the front rank is restored (row0={CountRow0(world, attacker)})");

            if (behindFirstGap != Entity.Null && lateralNeighbour != Entity.Null)
            {
                FormationMember behindMember = world.EntityManager.GetComponentData<FormationMember>(behindFirstGap);
                FormationMember neighbourMember = world.EntityManager.GetComponentData<FormationMember>(lateralNeighbour);
                Check(behindMember.SlotIndex != 0,
                    "reorganization: the man directly behind the gap does not take the exact same column");
                Check(neighbourMember.SlotIndex == 0,
                    "reorganization: the adjacent file closes the gap from the side");
            }

            SnapMovingSoldiers(world);
            Tick(world, ref elapsed);
            Check(HasValidRoster(world, attacker, 3),
                "reorganization: settled men own their slots");

            InjectCasualty(world, attacker, 1, 0);
            InjectCasualty(world, attacker, 2, 0);
            TickN(world, ref elapsed, 10);
            remaining = CountSoldiers(world, attacker);
            Check(remaining == 4 && CountRow0(world, attacker) >= 2,
                $"reorganization: leftovers close the front rank (remaining={remaining}, row0={CountRow0(world, attacker)})");
            Check(HasValidRoster(world, attacker, 3),
                "reorganization: multiple casualties still produce valid slots");

            InjectCasualty(world, attacker, 0, 0);
            TickN(world, ref elapsed, 10);
            remaining = CountSoldiers(world, attacker);
            Check(remaining == 3 && HasValidRoster(world, attacker, 3),
                $"reorganization: a worn formation stays valid (remaining={remaining})");
        }
        finally
        {
            world.Dispose();
        }
    }

    /// <summary>
    /// A reload timer belongs to the soldier: a nearby casualty and the reorganization that follows
    /// must not reset or pause it.
    /// </summary>
    private static void RunReloadDuringReorganizationScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            columns: 3,
            rows: 3,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, attacker, false);
            SetRanged(world, defender, false);

            Entity tracked = FindRearSoldier(world, attacker, 2);
            Check(tracked != Entity.Null, "reload test: found a rear-rank soldier to track");
            SetCombatState(world, tracked, new SoldierCombatState
            {
                ReloadDuration = 5f,
                ReloadTimer = 5f,
                Reloading = 1
            });

            // A middle-column loss forces the remaining men to close up.
            InjectCasualty(world, attacker, 1, 0);
            Tick(world, ref elapsed);

            float before = GetCombatState(world, tracked).ReloadTimer;
            Check(before > 0f && before < 5f,
                $"reload test: the casualty did not reset the reload ({before:0.00})");

            TickN(world, ref elapsed, 10);
            Check(CountMoving(world, attacker) > 0,
                "reload test: survivors are walking to their new slots");

            float after = GetCombatState(world, tracked).ReloadTimer;
            Check(after > 0f && after < before,
                $"reload test: reorganization did not reset the reload ({before:0.00} -> {after:0.00})");
        }
        finally
        {
            world.Dispose();
        }
    }

    /// <summary>A moving soldier may not fire, but he keeps reloading while he walks.</summary>
    private static void RunReloadContinuesWhileMovingScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, attacker, false);
            SetRanged(world, defender, false);

            Entity tracked = FindRow0Soldier(world, attacker);
            SetCombatState(world, tracked, new SoldierCombatState
            {
                ReloadDuration = 5f,
                ReloadTimer = 5f,
                Reloading = 1
            });
            world.EntityManager.SetComponentEnabled<SoldierMoving>(tracked, true);

            TickN(world, ref elapsed, 4);

            SoldierCombatState state = GetCombatState(world, tracked);
            Check(state.Reloading != 0 && state.ReloadTimer < 5f && state.ReloadTimer > 4.5f,
                $"a moving soldier keeps reloading ({state.ReloadTimer:0.00})");
        }
        finally
        {
            world.Dispose();
        }
    }

    /// <summary>One soldier who is not loaded must never hold the rest of the rank back.</summary>
    private static void RunOneUnreadySoldierScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, defender, false);

            Entity unready = FindRow0Soldier(world, attacker);
            SetCombatState(world, unready, new SoldierCombatState
            {
                ReloadDuration = 5f,
                ReloadTimer = 5f,
                Reloading = 1
            });

            Tick(world, ref elapsed);

            Check(GetCombat(world, attacker).Phase == VolleyPhase.Firing,
                "an unready soldier does not block the formation's firing opportunity");
            Check(CountParticipating(world, attacker) == 2,
                "only loaded soldiers take part in the opportunity");
        }
        finally
        {
            world.Dispose();
        }
    }

    /// <summary>Repeated casualties must not pause the firing cycle or move the whole formation.</summary>
    private static void RunIndependentFireDuringReorganizationScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            columns: 6,
            rows: 4,
            mode: GameMode.Battle);

        try
        {
            SetRanged(world, defender, false);
            Tick(world, ref elapsed);

            Check(GetCombat(world, attacker).VolleyId == 1,
                "integration: the first firing opportunity opened");

            TickN(world, ref elapsed, 4);

            InjectCasualty(world, attacker, 1, 0);
            InjectCasualty(world, attacker, 4, 0);
            Tick(world, ref elapsed);

            uint before = GetCombat(world, attacker).VolleyId;
            TickN(world, ref elapsed, 10);

            Check(GetCombat(world, attacker).VolleyId > before,
                "integration: the formation keeps firing while it reorganizes");
            Check(CountMoving(world, attacker) > 0,
                "integration: the gaps are closed by walking men");
            Check(CountMoving(world, attacker) <= 6,
                "integration: only the men around the gaps are moved");
            Check(CountSoldiers(world, attacker) == 22,
                "integration: casualties stay permanent");
            Check(HasValidRoster(world, attacker, 6),
                "integration: reorganization never gives two soldiers the same slot");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static void RunWipeResetsCombatScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out Entity defender,
            out double elapsed,
            columns: 2,
            rows: 1,
            mode: GameMode.Battle);

        try
        {
            Tick(world, ref elapsed);
            TickN(world, ref elapsed, 6);

            Check(CountSoldiers(world, attacker) == 0 && CountSoldiers(world, defender) == 0,
                "wipe: both single-rank formations are eliminated");
            Check(GetCombat(world, attacker).Phase == VolleyPhase.Ready &&
                  GetCombat(world, defender).Phase == VolleyPhase.Ready,
                "wipe: eliminated formations reset to Ready");
            Check(CountParticipating(world, attacker) == 0,
                "wipe: eliminated formations keep no participants");
        }
        finally
        {
            world.Dispose();
        }
    }

    /// <summary>
    /// A soldier that can never reach its slot must not keep SoldierMoving enabled forever, because
    /// that would block the whole formation from firing.
    /// </summary>
    private static void RunMovementTimeoutScenario()
    {
        var world = new World("MoveTimeout");
        try
        {
            var group = world.CreateSystemManaged<SimulationSystemGroup>();
            group.AddSystemToUpdateList(world.CreateSystem<SoldierMovementSystem>());

            EntityManager entityManager = world.EntityManager;
            Entity globals = entityManager.CreateEntity(typeof(FormationBattleSettings));
            entityManager.SetComponentData(globals, new FormationBattleSettings
            {
                MoveSpeed = 2f,
                TurnSpeed = 10f,
                ArriveDistance = 0.05f,
                SeparationRadius = 0.8f,
                SeparationWeight = 0.9f,
                StuckTimeLimit = 0.75f,
                WaypointTolerance = 0.35f,
                FacingBlendDistance = 1.5f,
                MoveTimeLimit = 1f
            });

            Entity stalled = CreateMovingSoldier(entityManager, new float3(0f, 0f, 0f), new float3(20f, 0f, 0f), 5f, 0f);
            Entity walking = CreateMovingSoldier(entityManager, new float3(6f, 0f, 0f), new float3(6f, 0f, 6f), 0f, 0f);

            double elapsed = 0;
            for (int i = 0; i < 4; i++)
            {
                elapsed += DeltaTime;
                world.SetTime(new TimeData(elapsed, DeltaTime));
                world.Update();
            }

            Check(!entityManager.IsComponentEnabled<SoldierMoving>(stalled),
                "movement: a soldier that cannot reach its slot is stopped instead of stalling forever");
            Check(entityManager.IsComponentEnabled<SoldierMoving>(walking),
                "movement: a soldier still marching keeps its move");

            SoldierMovement stalledMove = entityManager.GetComponentData<SoldierMovement>(stalled);
            Check(math.length(stalledMove.Target - entityManager.GetComponentData<LocalTransform>(stalled).Position) > 1f,
                "movement: the timed-out soldier is not teleported across the field");
        }
        finally
        {
            world.Dispose();
        }
    }

    private static Entity CreateMovingSoldier(
        EntityManager entityManager,
        float3 position,
        float3 target,
        float moveTime,
        float arriveTolerance)
    {
        Entity soldier = entityManager.CreateEntity(
            typeof(SoldierTag),
            typeof(LocalTransform),
            typeof(SoldierMovement),
            typeof(SoldierMoving),
            typeof(SoldierRingLink),
            typeof(PathWaypoint));

        entityManager.SetComponentData(soldier, LocalTransform.FromPositionRotationScale(position, quaternion.identity, 1f));
        entityManager.SetComponentData(soldier, new SoldierMovement
        {
            Target = target,
            NextWaypoint = target,
            Speed = 2f,
            StuckTime = 0f,
            WaypointIndex = 0,
            Facing = quaternion.identity,
            MoveTime = moveTime,
            ArriveTolerance = arriveTolerance
        });
        entityManager.SetComponentData(soldier, new SoldierRingLink { Ring = Entity.Null });
        entityManager.SetComponentEnabled<SoldierMoving>(soldier, true);

        DynamicBuffer<PathWaypoint> path = entityManager.GetBuffer<PathWaypoint>(soldier);
        path.Add(new PathWaypoint { Position = target });
        return soldier;
    }

    /// <summary>A move lock that was never released must not freeze a formation forever.</summary>
    private static void RunStaleMoveLockScenario()
    {
        World world = CreateWorld(
            out Entity attacker,
            out _,
            out double elapsed,
            mode: GameMode.Battle);

        try
        {
            FormationCombat combat = GetCombat(world, attacker);
            combat.MovePending = 1;
            combat.MovePendingTime = 5.5f;
            world.EntityManager.SetComponentData(attacker, combat);

            Tick(world, ref elapsed);

            Check(GetCombat(world, attacker).MovePending == 0,
                "stale move lock is released so the formation can fire and close up again");
        }
        finally
        {
            world.Dispose();
        }
    }

    /// <summary>Ticks the world until the formation reaches <paramref name="phase"/>.</summary>
    private static bool TickUntilPhase(
        World world,
        ref double elapsed,
        Entity formation,
        VolleyPhase phase,
        int maxTicks)
    {
        for (int i = 0; i < maxTicks; i++)
        {
            if (GetCombat(world, formation).Phase == phase)
                return true;

            Tick(world, ref elapsed);
        }

        return GetCombat(world, formation).Phase == phase;
    }

    /// <summary>Ticks until a specific soldier takes part in a volley again.</summary>
    private static bool TickUntilParticipates(
        World world,
        ref double elapsed,
        Entity soldier,
        int maxTicks)
    {
        for (int i = 0; i < maxTicks; i++)
        {
            if (IsParticipating(world, soldier))
                return true;

            Tick(world, ref elapsed);
        }

        return IsParticipating(world, soldier);
    }

    private static bool IsParticipating(World world, Entity soldier)
    {
        return world.EntityManager.HasComponent<SoldierVolleyMember>(soldier) &&
               world.EntityManager.GetComponentData<SoldierVolleyMember>(soldier).Participating != 0;
    }

    private static SoldierCombatState GetCombatState(World world, Entity soldier)
    {
        return world.EntityManager.GetComponentData<SoldierCombatState>(soldier);
    }

    private static void SetCombatState(World world, Entity soldier, SoldierCombatState state)
    {
        world.EntityManager.SetComponentData(soldier, state);
    }

    private static Entity FindRearSoldier(World world, Entity formation, int row)
    {
        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<SoldierTag>());
        using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);

        int length = math.min(entities.Length, members.Length);
        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation == formation && members[i].Row == row)
                return entities[i];
        }

        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation == formation)
                return entities[i];
        }

        return Entity.Null;
    }

    private static Entity FindSoldierAtSlot(World world, Entity formation, int slotIndex)
    {
        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<SoldierTag>());
        using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);

        int length = math.min(entities.Length, members.Length);
        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation == formation && members[i].SlotIndex == slotIndex)
                return entities[i];
        }

        return Entity.Null;
    }

    private static bool InjectCasualty(World world, Entity formation, int slotIndex, int row)
    {
        EntityManager entityManager = world.EntityManager;
        Entity target = Entity.Null;

        using (EntityQuery query = entityManager.CreateEntityQuery(
                   ComponentType.ReadOnly<FormationMember>(),
                   ComponentType.ReadOnly<SoldierTag>()))
        using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
        {
            for (int i = 0; i < entities.Length; i++)
            {
                FormationMember member = entityManager.GetComponentData<FormationMember>(entities[i]);
                if (member.Formation == formation && member.SlotIndex == slotIndex)
                {
                    target = entities[i];
                    break;
                }
            }
        }

        if (target == Entity.Null)
        {
            Debug.LogWarning($"[CombatVerify] no soldier in formation {formation.Index} at slot {slotIndex}");
            return false;
        }

        FormationMember targetMember = entityManager.GetComponentData<FormationMember>(target);

        using EntityQuery globalsQuery = entityManager.CreateEntityQuery(ComponentType.ReadWrite<CombatCasualty>());
        if (globalsQuery.IsEmptyIgnoreFilter)
            return false;

        DynamicBuffer<CombatCasualty> buffer = entityManager.GetBuffer<CombatCasualty>(globalsQuery.GetSingletonEntity());
        buffer.Add(new CombatCasualty
        {
            Formation = formation,
            Soldier = target,
            SlotIndex = targetMember.SlotIndex,
            Row = row,
            SlotPosition = targetMember.SlotPosition,
            VolleyId = 0
        });

        return true;
    }

    /// <summary>Every living soldier owns a distinct slot and the block has no interior holes.</summary>
    /// <summary>Every living soldier owns a slot inside the grid and no slot is owned twice.</summary>
    private static bool HasValidRoster(World world, Entity formation, int width)
    {
        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<SoldierTag>(),
            ComponentType.ReadOnly<FormationMember>());
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);

        FormationData data = entityManager.GetComponentData<FormationData>(formation);
        var slots = new NativeArray<int>(data.SoldierCount, Allocator.Temp);
        int count = 0;

        try
        {
            for (int i = 0; i < members.Length; i++)
            {
                if (members[i].Formation != formation)
                    continue;

                if (count >= slots.Length)
                    return false;

                slots[count++] = members[i].SlotIndex;
            }

            if (count != slots.Length)
                return false;

            return FormationReorganization.Validate(slots, width, data.SlotCount, out _);
        }
        finally
        {
            slots.Dispose();
        }
    }

    private static World CreateWorld(
        out Entity attacker,
        out Entity defender,
        out double elapsed,
        int columns = 3,
        int rows = 2,
        float range = 20f,
        float accuracy = 1f,
        GameMode mode = GameMode.Battle,
        byte lineOfSight = 0,
        byte unitBlocking = 0,
        float unitBlockerRadius = 0.5f)
    {
        var world = new World("CombatVerify");
        var group = world.CreateSystemManaged<SimulationSystemGroup>();
        group.AddSystemToUpdateList(world.CreateSystem<FormationCombatSystem>());
        group.AddSystemToUpdateList(world.CreateSystem<RangedDamageSystem>());
        group.AddSystemToUpdateList(world.CreateSystem<CasualtyReinforcementSystem>());
        group.AddSystemToUpdateList(world.CreateSystem<FormationReorganizationSystem>());

        EntityManager entityManager = world.EntityManager;

        Entity globals = entityManager.CreateEntity(
            typeof(GameModeState),
            typeof(FormationCombatSettings),
            typeof(FormationBattleSettings));
        entityManager.SetComponentData(globals, new GameModeState
        {
            Mode = mode,
            PlacementEpoch = 0
        });
        entityManager.SetComponentData(globals, new FormationCombatSettings
        {
            FallbackFireDuration = 0.2f,
            FallbackReloadDuration = 0.2f,
            ReleaseFraction = 0.5f,
            MuzzleHeight = 1.25f,
            TargetHeight = 1.1f,
            UnitBlockerRadius = unitBlockerRadius,
            ObstacleLayerMask = 0,
            LineOfSightEnabled = lineOfSight,
            UnitBlockingEnabled = unitBlocking,
            VolleyOpportunityFraction = 0.35f,
            ReloadJitterFraction = 0.1f,
            ReorganizeCooldown = 0.35f,
            ReorganizeMaxLateralSteps = 2,
            ReorganizeMaxRankAdvance = 2,
            ReorganizeMaxPasses = 3,
            ReorganizeLateralShare = 0.125f,
            ReorganizeMaxMoveDistance = 4f
        });
        entityManager.SetComponentData(globals, new FormationBattleSettings
        {
            MoveSpeed = 4f,
            TurnSpeed = 10f,
            ArriveDistance = 0.05f,
            SeparationRadius = 0.8f,
            SeparationWeight = 0.9f,
            StuckTimeLimit = 0.75f,
            WaypointTolerance = 0.35f,
            FacingBlendDistance = 1.5f,
            MoveTimeLimit = 10f
        });
        entityManager.AddBuffer<CombatCasualty>(globals);

        attacker = CreateFormation(
            entityManager,
            0,
            new float3(0f, 0f, 1f),
            quaternion.identity,
            columns,
            rows,
            range,
            accuracy);

        defender = CreateFormation(
            entityManager,
            1,
            new float3(0f, 0f, 9f),
            quaternion.Euler(0f, 180f, 0f),
            columns,
            rows,
            range,
            accuracy);

        FormationCombat attackerCombat = entityManager.GetComponentData<FormationCombat>(attacker);
        attackerCombat.Enemy = defender;
        entityManager.SetComponentData(attacker, attackerCombat);

        FormationCombat defenderCombat = entityManager.GetComponentData<FormationCombat>(defender);
        defenderCombat.Enemy = attacker;
        entityManager.SetComponentData(defender, defenderCombat);

        elapsed = 0;
        return world;
    }

    private static Entity CreateFormation(
        EntityManager entityManager,
        int index,
        float3 center,
        quaternion facing,
        int columns,
        int rows,
        float range,
        float accuracy)
    {
        Entity formation = entityManager.CreateEntity(
            typeof(FormationData),
            typeof(FormationCombat),
            typeof(FormationSlot));
        entityManager.SetComponentData(formation, new FormationData
        {
            Index = index,
            SoldierCount = 0,
            BaseColor = new float4(1f, 1f, 1f, 1f),
            Facing = facing,
            SlotsPerRow = columns,
            SlotCount = columns * rows
        });

        entityManager.SetComponentData(formation, new FormationCombat
        {
            IsRanged = 1,
            Enemy = Entity.Null,
            FiringRange = range,
            FireDuration = 0.2f,
            ReloadDuration = 0.2f,
            ReleaseTime = 0.1f,
            Accuracy = accuracy,
            Phase = VolleyPhase.Ready,
            PhaseTimer = 0f,
            ReleaseTimer = 0f,
            ReleasePending = 0,
            Released = 0,
            MovePending = 0,
            RosterDirty = 0,
            OpportunityTimer = 0f,
            ReorganizeTimer = 0f,
            VolleyId = 0
        });

        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                float3 position = SlotPosition(center, facing, columns, row, column);
                AddSoldier(entityManager, formation, position, row, row * columns + column, facing);
            }
        }

        // Spawning soldiers is structural, so the grid is written afterwards with a fresh handle.
        DynamicBuffer<FormationSlot> grid = entityManager.GetBuffer<FormationSlot>(formation);
        grid.ResizeUninitialized(columns * rows);
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
                grid[row * columns + column] = new FormationSlot { Position = SlotPosition(center, facing, columns, row, column) };
        }

        return formation;
    }

    private static float3 SlotPosition(float3 center, quaternion facing, int columns, int row, int column)
    {
        float3 local = new float3(column - (columns - 1) * 0.5f, 0f, 1f - row);
        return center + math.mul(facing, local);
    }

    private static Entity AddSoldier(
        World world,
        Entity formation,
        float3 position,
        int row,
        int slotIndex)
    {
        quaternion facing = world.EntityManager.GetComponentData<FormationData>(formation).Facing;
        return AddSoldier(world.EntityManager, formation, position, row, slotIndex, facing);
    }

    private static Entity AddSoldier(
        EntityManager entityManager,
        Entity formation,
        float3 position,
        int row,
        int slotIndex,
        quaternion facing)
    {
        Entity soldier = entityManager.CreateEntity(
            typeof(SoldierTag),
            typeof(LocalTransform),
            typeof(FormationMember),
            typeof(SoldierMovement),
            typeof(SoldierMoving),
            typeof(SoldierVolleyMember),
            typeof(SoldierCombatState));

        entityManager.SetComponentData(soldier, LocalTransform.FromPositionRotationScale(position, facing, 1f));
        entityManager.SetComponentData(soldier, new FormationMember
        {
            Formation = formation,
            SlotIndex = slotIndex,
            Row = row,
            SlotPosition = position
        });
        entityManager.SetComponentData(soldier, new SoldierMovement
        {
            Target = position,
            NextWaypoint = position,
            Speed = 4f,
            StuckTime = 0f,
            WaypointIndex = 0,
            Facing = facing
        });
        entityManager.SetComponentData(soldier, new SoldierVolleyMember
        {
            Participating = 0,
            Target = Entity.Null,
            VolleyId = 0
        });
        entityManager.SetComponentData(soldier, new SoldierCombatState());
        entityManager.SetComponentEnabled<SoldierMoving>(soldier, false);
        entityManager.AddBuffer<PathWaypoint>(soldier);

        FormationData data = entityManager.GetComponentData<FormationData>(formation);
        data.SoldierCount++;
        entityManager.SetComponentData(formation, data);

        return soldier;
    }

    private static void SetRanged(World world, Entity formation, bool ranged)
    {
        FormationCombat combat = world.EntityManager.GetComponentData<FormationCombat>(formation);
        combat.IsRanged = (byte)(ranged ? 1 : 0);
        world.EntityManager.SetComponentData(formation, combat);
    }

    private static void Tick(World world, ref double elapsed)
    {
        elapsed += DeltaTime;
        world.SetTime(new TimeData(elapsed, DeltaTime));
        world.Update();
    }

    private static void TickN(World world, ref double elapsed, int count)
    {
        for (int i = 0; i < count; i++)
            Tick(world, ref elapsed);
    }

    private static FormationCombat GetCombat(World world, Entity formation)
    {
        return world.EntityManager.GetComponentData<FormationCombat>(formation);
    }

    private static int CountSoldiers(World world, Entity formation)
    {
        using EntityQuery query = world.EntityManager.CreateEntityQuery(
            ComponentType.ReadOnly<SoldierTag>(),
            ComponentType.ReadOnly<FormationMember>());
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);

        int count = 0;
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation == formation)
                count++;
        }

        return count;
    }

    private static int CountRow0(World world, Entity formation)
    {
        return CountWhere(world, formation, member => member.Row == 0);
    }

    private static int CountRow1(World world, Entity formation)
    {
        return CountWhere(world, formation, member => member.Row == 1);
    }

    private static int CountWhere(World world, Entity formation, System.Func<FormationMember, bool> predicate)
    {
        using EntityQuery query = world.EntityManager.CreateEntityQuery(
            ComponentType.ReadOnly<SoldierTag>(),
            ComponentType.ReadOnly<FormationMember>());
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);

        int count = 0;
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Formation == formation && predicate(members[i]))
                count++;
        }

        return count;
    }

    private static int CountParticipating(World world, Entity formation)
    {
        using EntityQuery query = world.EntityManager.CreateEntityQuery(
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<SoldierVolleyMember>());
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);
        using NativeArray<SoldierVolleyMember> volleys = query.ToComponentDataArray<SoldierVolleyMember>(Allocator.Temp);

        int count = 0;
        int length = math.min(members.Length, volleys.Length);
        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation == formation && volleys[i].Participating != 0)
                count++;
        }

        return count;
    }

    private static int CountMoving(World world, Entity formation)
    {
        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<SoldierMoving>());
        using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);

        int count = 0;
        int length = math.min(entities.Length, members.Length);
        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation == formation &&
                entityManager.IsComponentEnabled<SoldierMoving>(entities[i]))
            {
                count++;
            }
        }

        return count;
    }

    private static Entity FindRow0Soldier(World world, Entity formation)
    {
        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<LocalTransform>());
        using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);

        int length = math.min(entities.Length, members.Length);
        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation == formation && members[i].Row == 0)
                return entities[i];
        }

        return Entity.Null;
    }

    private static Entity FindParticipatingSoldier(World world, Entity formation)
    {
        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<FormationMember>(),
            ComponentType.ReadOnly<SoldierVolleyMember>());
        using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
        using NativeArray<FormationMember> members = query.ToComponentDataArray<FormationMember>(Allocator.Temp);
        using NativeArray<SoldierVolleyMember> volleys = query.ToComponentDataArray<SoldierVolleyMember>(Allocator.Temp);

        int length = math.min(math.min(entities.Length, members.Length), volleys.Length);
        for (int i = 0; i < length; i++)
        {
            if (members[i].Formation == formation && volleys[i].Participating != 0)
                return entities[i];
        }

        return Entity.Null;
    }

    private static void SnapMovingSoldiers(World world)
    {
        EntityManager entityManager = world.EntityManager;
        using EntityQuery query = entityManager.CreateEntityQuery(
            ComponentType.ReadOnly<SoldierMovement>(),
            ComponentType.ReadOnly<LocalTransform>(),
            ComponentType.ReadOnly<SoldierMoving>());
        using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);

        for (int i = 0; i < entities.Length; i++)
        {
            Entity soldier = entities[i];
            if (!entityManager.IsComponentEnabled<SoldierMoving>(soldier))
                continue;

            SoldierMovement movement = entityManager.GetComponentData<SoldierMovement>(soldier);
            LocalTransform transform = entityManager.GetComponentData<LocalTransform>(soldier);
            transform.Position = movement.Target;
            entityManager.SetComponentData(soldier, transform);
            entityManager.SetComponentEnabled<SoldierMoving>(soldier, false);
            entityManager.GetBuffer<PathWaypoint>(soldier).Clear();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (condition)
        {
            Debug.Log($"[CombatVerify] PASS: {message}");
            return;
        }

        failures++;
        Debug.LogError($"[CombatVerify] FAIL: {message}");
    }
}
