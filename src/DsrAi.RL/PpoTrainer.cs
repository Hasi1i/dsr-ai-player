using DsrAi.Core;

namespace DsrAi.RL;

public sealed record PpoConfig(
    int TotalIterations = 140,
    int RolloutStepsPerIter = 2048,
    int EpochsPerIter = 4,
    int MiniBatchSize = 128,
    float LearningRate = 3.5e-4f,
    float Gamma = 0.99f,
    float GaeLambda = 0.95f,
    float ClipEps = 0.20f,
    float ValueCoef = 0.50f,
    float InitialEntropyCoef = 0.025f,
    float FinalEntropyCoef = 0.003f,
    float MaxGradNorm = 0.50f,
    int EvalEveryIters = 10);

public sealed record TrainingIterationStats(
    int Iteration,
    int EpisodesCompleted,
    float MeanEpisodeReward,
    float BossWinRate,
    float HollowWinRate,
    float MeanEntropy,
    float PolicyLoss,
    float ValueLoss);

public sealed record EvaluationReport(
    float BossWinRate,
    float HollowSingleWinRate,
    float HollowPairWinRate,
    float AvgBossDodges,
    float AvgBossReward,
    int[] BossActionCounts,
    int[] HollowActionCounts,
    float AvgHollowBlocks = 0f,
    float AvgBossHealDist = 0f,
    float SafeBossHealRatio = 0f,
    int BossDoubleChugs = 0,
    float BossHitlessRate = 0f,
    float HollowHitlessRate = 0f);

/// <summary>
/// Authentic Proximal Policy Optimization (PPO-Clip + GAE-lambda + Adam) trainer for
/// Dark Souls Remastered combat. Supports both fast offline curriculum training and
/// online live fine-tuning on trajectories collected from real Dark Souls Remastered gameplay.
/// </summary>
public sealed class PpoTrainer
{
    private readonly AttackDatabase _attacks;
    private readonly Random _rng;

    public PpoTrainer(AttackDatabase attacks, int seed = 2026)
    {
        _attacks = attacks;
        _rng = new Random(seed);
    }

    public List<TrainingIterationStats> Train(
        ActorCriticNetwork net,
        PpoConfig config,
        Action<TrainingIterationStats>? onIteration = null)
    {
        var env = new CombatTrainingEnv(_attacks, seed: _rng.Next());
        var history = new List<TrainingIterationStats>(config.TotalIterations);

        var n = config.RolloutStepsPerIter;
        var obsDim = net.ObsDim;

        var obsBuf = new float[n * obsDim];
        var actBuf = new int[n];
        var logProbBuf = new float[n];
        var valBuf = new float[n];
        var rewBuf = new float[n];
        var doneBuf = new bool[n];
        var advBuf = new float[n];
        var retBuf = new float[n];
        var indices = Enumerable.Range(0, n).ToArray();

        var curObs = new float[obsDim];
        var nextObs = new float[obsDim];
        var lastProbs = new float[net.ActionDim];
        env.Reset(SampleScenario(), curObs);

        var epReward = 0f;
        var bossWins = 0; var bossTotal = 0;
        var holWins = 0; var holTotal = 0;
        var completedRewards = new List<float>();

        ActorCriticNetwork? bestNet = null;
        var bestScore = float.NegativeInfinity;

        for (var iter = 1; iter <= config.TotalIterations; iter++)
        {
            bossWins = bossTotal = holWins = holTotal = 0;
            completedRewards.Clear();

            // 1. Collect rollout trajectory using current stochastic neural policy
            for (var step = 0; step < n; step++)
            {
                Array.Copy(curObs, 0, obsBuf, step * obsDim, obsDim);
                var (action, logProb, value, _) = net.SelectAction(curObs, _rng, deterministic: false);
                var outcome = env.Step((CombatAction)action, nextObs);

                actBuf[step] = action;
                logProbBuf[step] = logProb;
                valBuf[step] = value;
                rewBuf[step] = outcome.Reward;
                doneBuf[step] = outcome.Done;
                epReward += outcome.Reward;

                if (outcome.Done)
                {
                    completedRewards.Add(epReward);
                    net.TotalEpisodesTrained++;
                    if (env.CurrentScenario == CombatScenario.AsylumDemonBoss)
                    {
                        bossTotal++;
                        if (outcome.Victory) bossWins++;
                    }
                    else
                    {
                        holTotal++;
                        if (outcome.Victory) holWins++;
                    }
                    epReward = 0f;
                    env.Reset(SampleScenario(), curObs);
                }
                else
                {
                    Array.Copy(nextObs, curObs, obsDim);
                }
            }

            // 2. Compute GAE-lambda advantages and TD(lambda) returns
            net.Evaluate(curObs, lastProbs, out var lastVal);
            ComputeGae(rewBuf, valBuf, doneBuf, lastVal, config.Gamma, config.GaeLambda, advBuf, retBuf);

            // Normalize advantages (zero mean, unit std)
            NormalizeInPlace(advBuf);

            // 3. Multi-epoch clipped PPO updates with annealed learning rate & entropy
            var progress = (float)(iter - 1) / Math.Max(1, config.TotalIterations - 1);
            var lr = config.LearningRate * (1f - 0.65f * progress);
            var entCoef = config.InitialEntropyCoef + (config.FinalEntropyCoef - config.InitialEntropyCoef) * progress;

            var totalPolLoss = 0f;
            var totalValLoss = 0f;
            var totalEnt = 0f;
            var totalSamples = 0;

            for (var epoch = 0; epoch < config.EpochsPerIter; epoch++)
            {
                Shuffle(indices);
                for (var start = 0; start < n; start += config.MiniBatchSize)
                {
                    var end = Math.Min(n, start + config.MiniBatchSize);
                    var batchCount = end - start;
                    var invBatch = 1f / batchCount;

                    net.ZeroGradients();
                    for (var bi = start; bi < end; bi++)
                    {
                        var idx = indices[bi];
                        var obsSlice = obsBuf.AsSpan(idx * obsDim, obsDim);
                        var (pl, vl, ent) = net.AccumulatePpoSample(
                            obsSlice,
                            actBuf[idx],
                            logProbBuf[idx],
                            advBuf[idx],
                            retBuf[idx],
                            config.ClipEps,
                            config.ValueCoef,
                            entCoef,
                            invBatch);

                        totalPolLoss += pl;
                        totalValLoss += vl;
                        totalEnt += ent;
                        totalSamples++;
                    }

                    net.StepAdam(lr, config.MaxGradNorm);
                }
            }

            var bossWr = bossTotal > 0 ? (float)bossWins / bossTotal : net.LastBossWinRate;
            var holWr = holTotal > 0 ? (float)holWins / holTotal : net.LastHollowWinRate;
            net.LastBossWinRate = bossWr;
            net.LastHollowWinRate = holWr;

            var stats = new TrainingIterationStats(
                iter,
                completedRewards.Count,
                completedRewards.Count > 0 ? completedRewards.Average() : 0f,
                bossWr,
                holWr,
                totalEnt / Math.Max(1, totalSamples),
                totalPolLoss / Math.Max(1, totalSamples),
                totalValLoss / Math.Max(1, totalSamples));

            history.Add(stats);
            onIteration?.Invoke(stats);

            if (config.EvalEveryIters > 0 && (iter % config.EvalEveryIters == 0 || iter == config.TotalIterations))
            {
                var snapEval = EvaluatePolicy(net, episodesPerScenario: 20);
                var score = snapEval.BossWinRate * 3.5f
                    + snapEval.HollowSingleWinRate * 2.5f
                    + snapEval.HollowPairWinRate * 2.5f
                    + snapEval.BossHitlessRate * 2.5f
                    + snapEval.HollowHitlessRate * 1.5f
                    + snapEval.AvgBossReward * 0.03f
                    + Math.Min(snapEval.AvgHollowBlocks, 1.2f) * 0.25f
                    + snapEval.SafeBossHealRatio * 0.55f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestNet = net.Clone();
                }
            }
        }

        if (bestNet is not null)
            net.CopyWeightsFrom(bestNet);

        return history;
    }

    /// <summary>
    /// Performs a live online PPO fine-tuning update directly on a real combat episode
    /// collected from Dark Souls Remastered!
    /// </summary>
    public void FineTuneOnLiveEpisode(
        ActorCriticNetwork net,
        IReadOnlyList<LiveTransition> transitions,
        float learningRate = 1.5e-5f,
        int epochs = 1)
    {
        if (transitions.Count < 4) return;

        var n = transitions.Count;
        var rews = new float[n];
        var vals = new float[n];
        var dones = new bool[n];
        var advs = new float[n];
        var rets = new float[n];

        for (var i = 0; i < n; i++)
        {
            rews[i] = transitions[i].Reward;
            vals[i] = transitions[i].Value;
            dones[i] = transitions[i].Done;
        }

        ComputeGae(rews, vals, dones, lastValue: 0f, gamma: 0.99f, lambda: 0.95f, advs, rets);
        NormalizeInPlace(advs);

        var invN = 1f / n;
        for (var ep = 0; ep < epochs; ep++)
        {
            net.ZeroGradients();
            for (var i = 0; i < n; i++)
            {
                net.AccumulatePpoSample(
                    transitions[i].Obs,
                    transitions[i].Action,
                    transitions[i].LogProb,
                    advs[i],
                    rets[i],
                    clipEps: 0.15f,
                    valueCoef: 0.5f,
                    entropyCoef: 0.005f,
                    invBatchSize: invN);
            }
            net.StepAdam(learningRate, maxGradNorm: 0.4f);
        }
        net.TotalEpisodesTrained++;
    }

    public EvaluationReport EvaluatePolicy(ActorCriticNetwork net, int episodesPerScenario = 30)
    {
        var evalRng = new Random(9001);
        var env = new CombatTrainingEnv(_attacks, seed: 7777);
        var obs = new float[net.ObsDim];

        (float WinRate, float HitlessRate, float AvgDodges, float AvgBlocks, float AvgReward, float AvgHealDist, float SafeHealRatio, int DoubleChugs, int[] ActionCounts) Eval(CombatScenario sc)
        {
            var wins = 0;
            var hitlessWins = 0;
            var dodges = 0;
            var blocks = 0;
            var totalRew = 0f;
            var healCount = 0;
            var safeHealCount = 0;
            var healDistSum = 0f;
            var doubleChugs = 0;
            var counts = new int[net.ActionDim];
            for (var ep = 0; ep < episodesPerScenario; ep++)
            {
                env.Reset(sc, obs);
                for (var t = 0; t < 650; t++)
                {
                    var (act, _, _, _) = net.SelectAction(obs, evalRng, deterministic: true);
                    counts[act]++;
                    var res = env.Step((CombatAction)act, obs);
                    totalRew += res.Reward;
                    if (res.PerfectDodge) dodges++;
                    if (res.CleanBlock) blocks++;
                    if (res.EstusStartDist > 0f)
                    {
                        healCount++;
                        healDistSum += res.EstusStartDist;
                        if (res.SafeEstusStarted) safeHealCount++;
                        if (res.DoubleChugUsed) doubleChugs++;
                    }
                    if (res.Done)
                    {
                        if (res.Victory) wins++;
                        if (res.HitlessVictory) hitlessWins++;
                        break;
                    }
                }
            }
            return (
                (float)wins / episodesPerScenario,
                (float)hitlessWins / episodesPerScenario,
                (float)dodges / episodesPerScenario,
                (float)blocks / episodesPerScenario,
                totalRew / episodesPerScenario,
                healCount > 0 ? healDistSum / healCount : 0f,
                healCount > 0 ? (float)safeHealCount / healCount : 0f,
                doubleChugs,
                counts);
        }

        var boss = Eval(CombatScenario.AsylumDemonBoss);
        var hol1 = Eval(CombatScenario.CorridorHollowSingle);
        var hol2 = Eval(CombatScenario.CorridorHollowPair);

        var holCounts = new int[net.ActionDim];
        for (var i = 0; i < net.ActionDim; i++)
            holCounts[i] = hol1.ActionCounts[i] + hol2.ActionCounts[i];

        net.LastBossWinRate = boss.WinRate;
        net.LastHollowWinRate = (hol1.WinRate + hol2.WinRate) * 0.5f;

        return new EvaluationReport(
            boss.WinRate,
            hol1.WinRate,
            hol2.WinRate,
            boss.AvgDodges,
            boss.AvgReward,
            boss.ActionCounts,
            holCounts,
            AvgHollowBlocks: (hol1.AvgBlocks + hol2.AvgBlocks) * 0.5f,
            AvgBossHealDist: boss.AvgHealDist,
            SafeBossHealRatio: boss.SafeHealRatio,
            BossDoubleChugs: boss.DoubleChugs,
            BossHitlessRate: boss.HitlessRate,
            HollowHitlessRate: (hol1.HitlessRate + hol2.HitlessRate) * 0.5f);
    }

    private CombatScenario SampleScenario()
    {
        var r = _rng.NextDouble();
        if (r < 0.42) return CombatScenario.AsylumDemonBoss;
        if (r < 0.72) return CombatScenario.CorridorHollowSingle;
        return CombatScenario.CorridorHollowPair;
    }

    private static void ComputeGae(
        float[] rewards,
        float[] values,
        bool[] dones,
        float lastValue,
        float gamma,
        float lambda,
        float[] advantages,
        float[] returns)
    {
        var gae = 0f;
        for (var t = rewards.Length - 1; t >= 0; t--)
        {
            var nextNonTerminal = dones[t] ? 0f : 1f;
            var nextVal = t == rewards.Length - 1 ? lastValue : values[t + 1];
            var delta = rewards[t] + gamma * nextVal * nextNonTerminal - values[t];
            gae = delta + gamma * lambda * nextNonTerminal * gae;
            advantages[t] = gae;
            returns[t] = gae + values[t];
        }
    }

    private static void NormalizeInPlace(float[] arr)
    {
        var mean = 0f;
        for (var i = 0; i < arr.Length; i++) mean += arr[i];
        mean /= Math.Max(1, arr.Length);

        var varSum = 0f;
        for (var i = 0; i < arr.Length; i++)
        {
            var d = arr[i] - mean;
            varSum += d * d;
        }
        var std = MathF.Sqrt(varSum / Math.Max(1, arr.Length)) + 1e-6f;
        for (var i = 0; i < arr.Length; i++)
            arr[i] = (arr[i] - mean) / std;
    }

    private void Shuffle(int[] arr)
    {
        for (var i = arr.Length - 1; i > 0; i--)
        {
            var j = _rng.Next(i + 1);
            (arr[i], arr[j]) = (arr[j], arr[i]);
        }
    }
}

public sealed record LiveTransition(float[] Obs, int Action, float LogProb, float Value, float Reward, bool Done);
