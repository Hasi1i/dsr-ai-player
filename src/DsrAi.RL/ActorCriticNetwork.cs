using System.Text.Json;

namespace DsrAi.RL;

/// <summary>
/// Pure-C# Actor-Critic MLP with separate Policy (Actor) and Value (Critic) networks,
/// analytical backpropagation, and Adam optimization. Zero native dependencies, < 0.02 ms inference.
/// Architecture:
///   Actor : ObsDim(26) -> Linear(H) + Tanh -> Linear(H) + Tanh -> Linear(ActDim=10) -> Softmax
///   Critic: ObsDim(26) -> Linear(H) + Tanh -> Linear(H) + Tanh -> Linear(1)
/// </summary>
public sealed class ActorCriticNetwork
{
    public int ObsDim { get; }
    public int HiddenDim { get; }
    public int ActionDim { get; }

    public int TotalUpdates { get; set; }
    public int TotalEpisodesTrained { get; set; }
    public float LastBossWinRate { get; set; }
    public float LastHollowWinRate { get; set; }

    // Actor layers
    internal readonly DenseLayer ActorL1;
    internal readonly DenseLayer ActorL2;
    internal readonly DenseLayer ActorOut;

    // Critic layers
    internal readonly DenseLayer CriticL1;
    internal readonly DenseLayer CriticL2;
    internal readonly DenseLayer CriticOut;

    private readonly DenseLayer[] _allLayers;

    public ActorCriticNetwork(int obsDim = CombatFeatureExtractor.ObsDim, int hiddenDim = 96, int actionDim = CombatActionInfo.Count, int seed = 1337)
    {
        ObsDim = obsDim;
        HiddenDim = hiddenDim;
        ActionDim = actionDim;

        var rng = new Random(seed);
        ActorL1 = new DenseLayer(obsDim, hiddenDim, rng, gain: MathF.Sqrt(2f));
        ActorL2 = new DenseLayer(hiddenDim, hiddenDim, rng, gain: MathF.Sqrt(2f));
        ActorOut = new DenseLayer(hiddenDim, actionDim, rng, gain: 0.05f); // small init for near-uniform initial policy

        CriticL1 = new DenseLayer(obsDim, hiddenDim, rng, gain: MathF.Sqrt(2f));
        CriticL2 = new DenseLayer(hiddenDim, hiddenDim, rng, gain: MathF.Sqrt(2f));
        CriticOut = new DenseLayer(hiddenDim, 1, rng, gain: 1.0f);

        _allLayers = [ActorL1, ActorL2, ActorOut, CriticL1, CriticL2, CriticOut];
    }

    public int ParameterCount => _allLayers.Sum(l => l.Weights.Length + l.Biases.Length);

    public void Evaluate(ReadOnlySpan<float> obs, Span<float> actionProbs, out float value)
    {
        Span<float> a1 = stackalloc float[HiddenDim];
        Span<float> a2 = stackalloc float[HiddenDim];
        Span<float> logits = stackalloc float[ActionDim];

        ActorL1.ForwardTanh(obs, a1);
        ActorL2.ForwardTanh(a1, a2);
        ActorOut.ForwardLinear(a2, logits);
        Softmax(logits, actionProbs);

        Span<float> c1 = stackalloc float[HiddenDim];
        Span<float> c2 = stackalloc float[HiddenDim];
        Span<float> vOut = stackalloc float[1];
        CriticL1.ForwardTanh(obs, c1);
        CriticL2.ForwardTanh(c1, c2);
        CriticOut.ForwardLinear(c2, vOut);
        value = vOut[0];
    }

    public (int Action, float LogProb, float Value, float Confidence) SelectAction(
        ReadOnlySpan<float> obs,
        Random rng,
        bool deterministic = false,
        float temperature = 1.0f)
    {
        Span<float> probs = stackalloc float[ActionDim];
        Evaluate(obs, probs, out var value);

        if (deterministic)
        {
            var best = 0;
            var bestP = probs[0];
            for (var i = 1; i < ActionDim; i++)
            {
                if (probs[i] > bestP)
                {
                    bestP = probs[i];
                    best = i;
                }
            }
            return (best, MathF.Log(Math.Max(bestP, 1e-8f)), value, bestP);
        }

        if (MathF.Abs(temperature - 1.0f) > 0.01f)
        {
            var sum = 0f;
            var invT = 1f / Math.Max(temperature, 0.05f);
            for (var i = 0; i < ActionDim; i++)
            {
                probs[i] = MathF.Pow(Math.Max(probs[i], 1e-8f), invT);
                sum += probs[i];
            }
            for (var i = 0; i < ActionDim; i++)
                probs[i] /= sum;
        }

        var r = (float)rng.NextDouble();
        var acc = 0f;
        var chosen = ActionDim - 1;
        for (var i = 0; i < ActionDim; i++)
        {
            acc += probs[i];
            if (r <= acc)
            {
                chosen = i;
                break;
            }
        }
        return (chosen, MathF.Log(Math.Max(probs[chosen], 1e-8f)), value, probs[chosen]);
    }

    public void ZeroGradients()
    {
        foreach (var l in _allLayers) l.ZeroGrads();
    }

    /// <summary>
    /// Accumulates analytical gradients for one PPO mini-batch sample (actor clipped surrogate +
    /// entropy bonus + critic MSE value loss).
    /// </summary>
    public (float PolicyLoss, float ValueLoss, float Entropy) AccumulatePpoSample(
        ReadOnlySpan<float> obs,
        int action,
        float oldLogProb,
        float advantage,
        float returnTarget,
        float clipEps,
        float valueCoef,
        float entropyCoef,
        float invBatchSize)
    {
        // Forward Actor (retain hidden activations for backprop)
        Span<float> a1 = stackalloc float[HiddenDim];
        Span<float> a2 = stackalloc float[HiddenDim];
        Span<float> logits = stackalloc float[ActionDim];
        Span<float> probs = stackalloc float[ActionDim];

        ActorL1.ForwardTanh(obs, a1);
        ActorL2.ForwardTanh(a1, a2);
        ActorOut.ForwardLinear(a2, logits);
        Softmax(logits, probs);

        var pAct = Math.Max(probs[action], 1e-8f);
        var logProb = MathF.Log(pAct);
        var ratio = MathF.Exp(Math.Clamp(logProb - oldLogProb, -10f, 10f));
        var surr1 = ratio * advantage;
        var clippedRatio = Math.Clamp(ratio, 1f - clipEps, 1f + clipEps);
        var surr2 = clippedRatio * advantage;

        var policyLoss = -MathF.Min(surr1, surr2);

        // Entropy H = -sum(p_i * log(p_i))
        var entropy = 0f;
        Span<float> logProbs = stackalloc float[ActionDim];
        for (var i = 0; i < ActionDim; i++)
        {
            var lp = MathF.Log(Math.Max(probs[i], 1e-8f));
            logProbs[i] = lp;
            entropy -= probs[i] * lp;
        }

        // Gradient of total actor loss w.r.t. logits:
        // d(-min(r*A, clip(r)*A))/d(logProb) = -ratio * advantage (if unclipped) else 0
        var unclippedActive = (advantage >= 0f && ratio <= 1f + clipEps) || (advantage < 0f && ratio >= 1f - clipEps);
        var dLossDLogProb = unclippedActive ? -ratio * advantage : 0f;

        // d(logProb_a)/d(logit_i) = (i == a ? 1 : 0) - probs[i]
        // d(-entropyCoef * H)/d(logit_i) = entropyCoef * probs[i] * (logProbs[i] + H)
        Span<float> dLogits = stackalloc float[ActionDim];
        for (var i = 0; i < ActionDim; i++)
        {
            var dSurr = dLossDLogProb * ((i == action ? 1f : 0f) - probs[i]);
            var dEnt = entropyCoef * probs[i] * (logProbs[i] + entropy);
            dLogits[i] = (dSurr + dEnt) * invBatchSize;
        }

        // Backprop Actor
        Span<float> dA2 = stackalloc float[HiddenDim];
        Span<float> dA1 = stackalloc float[HiddenDim];
        Span<float> dUnused = stackalloc float[ObsDim];
        ActorOut.BackwardLinear(a2, dLogits, dA2);
        ActorL2.BackwardTanh(a1, a2, dA2, dA1);
        ActorL1.BackwardTanh(obs, a1, dA1, dUnused);

        // Forward Critic
        Span<float> c1 = stackalloc float[HiddenDim];
        Span<float> c2 = stackalloc float[HiddenDim];
        Span<float> vOut = stackalloc float[1];
        CriticL1.ForwardTanh(obs, c1);
        CriticL2.ForwardTanh(c1, c2);
        CriticOut.ForwardLinear(c2, vOut);

        var diff = vOut[0] - returnTarget;
        var valueLoss = 0.5f * diff * diff;
        Span<float> dV = [valueCoef * diff * invBatchSize];

        // Backprop Critic
        Span<float> dC2 = stackalloc float[HiddenDim];
        Span<float> dC1 = stackalloc float[HiddenDim];
        CriticOut.BackwardLinear(c2, dV, dC2);
        CriticL2.BackwardTanh(c1, c2, dC2, dC1);
        CriticL1.BackwardTanh(obs, c1, dC1, dUnused);

        return (policyLoss, valueLoss, entropy);
    }

    public void StepAdam(float learningRate, float maxGradNorm = 0.5f)
    {
        // Global gradient norm clipping (critical for PPO stability)
        var gradNormSq = 0f;
        foreach (var l in _allLayers)
            gradNormSq += l.GradNormSq();

        var gradNorm = MathF.Sqrt(gradNormSq);
        var scale = gradNorm > maxGradNorm ? maxGradNorm / (gradNorm + 1e-8f) : 1f;

        TotalUpdates++;
        foreach (var l in _allLayers)
            l.ApplyAdam(learningRate, scale, TotalUpdates);
    }

    public ActorCriticNetwork Clone()
    {
        var copy = new ActorCriticNetwork(ObsDim, HiddenDim, ActionDim);
        copy.TotalUpdates = TotalUpdates;
        copy.TotalEpisodesTrained = TotalEpisodesTrained;
        copy.LastBossWinRate = LastBossWinRate;
        copy.LastHollowWinRate = LastHollowWinRate;
        for (var i = 0; i < _allLayers.Length; i++)
        {
            Array.Copy(_allLayers[i].Weights, copy._allLayers[i].Weights, _allLayers[i].Weights.Length);
            Array.Copy(_allLayers[i].Biases, copy._allLayers[i].Biases, _allLayers[i].Biases.Length);
        }
        return copy;
    }

    public void CopyWeightsFrom(ActorCriticNetwork other)
    {
        TotalUpdates = other.TotalUpdates;
        TotalEpisodesTrained = other.TotalEpisodesTrained;
        LastBossWinRate = other.LastBossWinRate;
        LastHollowWinRate = other.LastHollowWinRate;
        for (var i = 0; i < _allLayers.Length; i++)
        {
            Array.Copy(other._allLayers[i].Weights, _allLayers[i].Weights, _allLayers[i].Weights.Length);
            Array.Copy(other._allLayers[i].Biases, _allLayers[i].Biases, _allLayers[i].Biases.Length);
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dto = new ModelDto
        {
            ObsDim = ObsDim,
            HiddenDim = HiddenDim,
            ActionDim = ActionDim,
            TotalUpdates = TotalUpdates,
            TotalEpisodesTrained = TotalEpisodesTrained,
            LastBossWinRate = LastBossWinRate,
            LastHollowWinRate = LastHollowWinRate,
            Layers = _allLayers.Select(l => new LayerDto { W = l.Weights, B = l.Biases }).ToArray(),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(dto));
    }

    public static ActorCriticNetwork Load(string path)
    {
        var dto = JsonSerializer.Deserialize<ModelDto>(File.ReadAllText(path))
            ?? throw new InvalidDataException($"Invalid model file: {path}");

        var net = new ActorCriticNetwork(dto.ObsDim, dto.HiddenDim, dto.ActionDim);
        net.TotalUpdates = dto.TotalUpdates;
        net.TotalEpisodesTrained = dto.TotalEpisodesTrained;
        net.LastBossWinRate = dto.LastBossWinRate;
        net.LastHollowWinRate = dto.LastHollowWinRate;

        if (dto.Layers.Length != net._allLayers.Length)
            throw new InvalidDataException("Model layer count mismatch.");

        for (var i = 0; i < net._allLayers.Length; i++)
        {
            Array.Copy(dto.Layers[i].W, net._allLayers[i].Weights, net._allLayers[i].Weights.Length);
            Array.Copy(dto.Layers[i].B, net._allLayers[i].Biases, net._allLayers[i].Biases.Length);
        }
        return net;
    }

    private static void Softmax(ReadOnlySpan<float> logits, Span<float> probs)
    {
        var max = logits[0];
        for (var i = 1; i < logits.Length; i++)
            if (logits[i] > max) max = logits[i];

        var sum = 0f;
        for (var i = 0; i < logits.Length; i++)
        {
            var e = MathF.Exp(Math.Clamp(logits[i] - max, -30f, 30f));
            probs[i] = e;
            sum += e;
        }
        var inv = 1f / Math.Max(sum, 1e-8f);
        for (var i = 0; i < probs.Length; i++)
            probs[i] *= inv;
    }

    internal sealed class DenseLayer
    {
        public readonly int InDim;
        public readonly int OutDim;
        public readonly float[] Weights; // [OutDim * InDim]
        public readonly float[] Biases;  // [OutDim]
        public readonly float[] GradW;
        public readonly float[] GradB;
        private readonly float[] _mW, _vW, _mB, _vB;

        public DenseLayer(int inDim, int outDim, Random rng, float gain)
        {
            InDim = inDim;
            OutDim = outDim;
            Weights = new float[outDim * inDim];
            Biases = new float[outDim];
            GradW = new float[outDim * inDim];
            GradB = new float[outDim];
            _mW = new float[outDim * inDim];
            _vW = new float[outDim * inDim];
            _mB = new float[outDim];
            _vB = new float[outDim];

            var std = gain * MathF.Sqrt(1f / inDim);
            for (var i = 0; i < Weights.Length; i++)
            {
                // Box-Muller normal initialization
                var u1 = Math.Max(1e-7, rng.NextDouble());
                var u2 = rng.NextDouble();
                var z = MathF.Sqrt(-2f * MathF.Log((float)u1)) * MathF.Cos(2f * MathF.PI * (float)u2);
                Weights[i] = z * std;
            }
        }

        public void ForwardLinear(ReadOnlySpan<float> x, Span<float> y)
        {
            for (var o = 0; o < OutDim; o++)
            {
                var sum = Biases[o];
                var row = o * InDim;
                for (var i = 0; i < InDim; i++)
                    sum += Weights[row + i] * x[i];
                y[o] = sum;
            }
        }

        public void ForwardTanh(ReadOnlySpan<float> x, Span<float> y)
        {
            for (var o = 0; o < OutDim; o++)
            {
                var sum = Biases[o];
                var row = o * InDim;
                for (var i = 0; i < InDim; i++)
                    sum += Weights[row + i] * x[i];
                y[o] = MathF.Tanh(sum);
            }
        }

        public void BackwardLinear(ReadOnlySpan<float> x, ReadOnlySpan<float> dY, Span<float> dX)
        {
            dX.Clear();
            for (var o = 0; o < OutDim; o++)
            {
                var g = dY[o];
                GradB[o] += g;
                var row = o * InDim;
                for (var i = 0; i < InDim; i++)
                {
                    GradW[row + i] += g * x[i];
                    dX[i] += Weights[row + i] * g;
                }
            }
        }

        public void BackwardTanh(ReadOnlySpan<float> x, ReadOnlySpan<float> yTanh, ReadOnlySpan<float> dY, Span<float> dX)
        {
            dX.Clear();
            for (var o = 0; o < OutDim; o++)
            {
                var tanhVal = yTanh[o];
                var g = dY[o] * (1f - tanhVal * tanhVal);
                GradB[o] += g;
                var row = o * InDim;
                for (var i = 0; i < InDim; i++)
                {
                    GradW[row + i] += g * x[i];
                    dX[i] += Weights[row + i] * g;
                }
            }
        }

        public void ZeroGrads()
        {
            Array.Clear(GradW);
            Array.Clear(GradB);
        }

        public float GradNormSq()
        {
            var s = 0f;
            for (var i = 0; i < GradW.Length; i++) s += GradW[i] * GradW[i];
            for (var i = 0; i < GradB.Length; i++) s += GradB[i] * GradB[i];
            return s;
        }

        public void ApplyAdam(float lr, float gradScale, int t)
        {
            const float beta1 = 0.9f;
            const float beta2 = 0.999f;
            const float eps = 1e-8f;
            var bc1 = 1f - MathF.Pow(beta1, t);
            var bc2 = 1f - MathF.Pow(beta2, t);

            for (var i = 0; i < Weights.Length; i++)
            {
                var g = GradW[i] * gradScale;
                _mW[i] = beta1 * _mW[i] + (1f - beta1) * g;
                _vW[i] = beta2 * _vW[i] + (1f - beta2) * g * g;
                var mHat = _mW[i] / bc1;
                var vHat = _vW[i] / bc2;
                Weights[i] -= lr * mHat / (MathF.Sqrt(vHat) + eps);
            }

            for (var i = 0; i < Biases.Length; i++)
            {
                var g = GradB[i] * gradScale;
                _mB[i] = beta1 * _mB[i] + (1f - beta1) * g;
                _vB[i] = beta2 * _vB[i] + (1f - beta2) * g * g;
                var mHat = _mB[i] / bc1;
                var vHat = _vB[i] / bc2;
                Biases[i] -= lr * mHat / (MathF.Sqrt(vHat) + eps);
            }
        }
    }

    private sealed class ModelDto
    {
        public int ObsDim { get; set; }
        public int HiddenDim { get; set; }
        public int ActionDim { get; set; }
        public int TotalUpdates { get; set; }
        public int TotalEpisodesTrained { get; set; }
        public float LastBossWinRate { get; set; }
        public float LastHollowWinRate { get; set; }
        public LayerDto[] Layers { get; set; } = [];
    }

    private sealed class LayerDto
    {
        public float[] W { get; set; } = [];
        public float[] B { get; set; } = [];
    }
}
