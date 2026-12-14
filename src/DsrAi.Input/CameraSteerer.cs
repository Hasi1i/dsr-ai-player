using DsrAi.Core;

namespace DsrAi.Input;

/// <summary>
/// Converts a desired 3D movement target (and optional look target) into smooth WASD + mouse
/// camera steering. Uses direct ChrFollowCam yaw when valid, and automatically calibrates/tracks
/// yaw from live player displacement if camera memory is unavailable or X-inverted.
/// Also tracks rolling progress to detect and break out of corner/doorframe snags.
/// </summary>
public sealed class CameraSteerer
{
    private readonly float _pixelsPerRadian;
    private float _mousePolarity = 1f;
    private float _estimatedCameraYaw;
    private bool _hasEstimatedYaw;
    private Vec3 _prevPos;
    private bool _hasPrevPos;
    private float _prevSentForward;
    private float _prevSentRight;
    private float _prevSentMouseDx;
    private float _prevCameraYaw;
    private int _polaritySamples;
    private int _polarityInvertedVotes;

    // Anti-stuck progress tracker
    private Vec3 _progressAnchor;
    private double _progressAnchorTime;
    private float _unstuckRemaining;
    private int _unstuckDirection = 1;
    private int _consecutiveUnstucks;
    private bool _wasRequestingMove;
    private double _suppressAntiStuckUntil = -1;

    // Sprint Schmitt-trigger hysteresis so stamina/turn boundaries never chatter Space -> accidental DS1 Jump!
    private bool _sprintEngaged;
    private double _sprintCooldownUntil = -1;

    public float EffectiveCameraYaw => _estimatedCameraYaw;
    public bool IsUnstuckActive => _unstuckRemaining > 0f;
    public int UnstuckCount { get; private set; }

    public CameraSteerer(float mousePixelsPerRadian = 420f)
    {
        _pixelsPerRadian = Math.Max(80f, mousePixelsPerRadian);
    }

    public void SuppressAntiStuckUntil(double untilTimestampSeconds)
    {
        if (untilTimestampSeconds > _suppressAntiStuckUntil)
            _suppressAntiStuckUntil = untilTimestampSeconds;
        _unstuckRemaining = 0f;
        _consecutiveUnstucks = 0;
        _wasRequestingMove = false;
    }

    public void Reset(Vec3 currentPos, double nowSeconds)
    {
        _progressAnchor = currentPos;
        _progressAnchorTime = nowSeconds;
        _unstuckRemaining = 0f;
        _consecutiveUnstucks = 0;
        _wasRequestingMove = false;
        _hasPrevPos = false;
        _suppressAntiStuckUntil = -1;
        _sprintEngaged = false;
        _sprintCooldownUntil = -1;
        _mousePolarity = 1f;
        _polaritySamples = 0;
        _polarityInvertedVotes = 0;
    }

    public void UpdateObservation(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;

        if (snap.Camera.IsMemoryValid)
        {
            // Auto-detect inverted camera X if turning mouse right consistently decreases yaw
            // (Skip while Locked-On since target tracking rotates the camera independently of mouse input!)
            if (!snap.Camera.IsLockedOn && _hasEstimatedYaw && MathF.Abs(_prevSentMouseDx) > 8f && _polaritySamples < 12)
            {
                var dYaw = Math3D.AngleDelta(_prevCameraYaw, snap.Camera.Yaw);
                if (MathF.Abs(dYaw) > 0.015f)
                {
                    _polaritySamples++;
                    if (MathF.Sign(dYaw) != MathF.Sign(_prevSentMouseDx * _mousePolarity))
                        _polarityInvertedVotes++;
                    if (_polaritySamples >= 6 && _polarityInvertedVotes >= 5)
                    {
                        _mousePolarity = -_mousePolarity;
                        _polaritySamples = 0;
                        _polarityInvertedVotes = 0;
                    }
                }
            }
            _prevCameraYaw = snap.Camera.Yaw;
            _estimatedCameraYaw = snap.Camera.Yaw;
            _hasEstimatedYaw = true;
        }
        else
        {
            // Fallback: propagate estimate from sent mouse delta and recalibrate from movement velocity!
            if (_hasEstimatedYaw && MathF.Abs(_prevSentMouseDx) > 0.5f)
            {
                _estimatedCameraYaw = Math3D.WrapAngle(_estimatedCameraYaw + (_prevSentMouseDx * _mousePolarity) / _pixelsPerRadian);
            }
            if (_hasPrevPos && dtSeconds > 0.001f)
            {
                var disp = pos - _prevPos;
                var planarDist = disp.PlanarLength;
                if (planarDist > 0.03f && MathF.Abs(_prevSentForward) > 0.5f && MathF.Abs(_prevSentRight) < 0.25f)
                {
                    var travelYaw = Math3D.YawFromDirection(disp.X, disp.Z);
                    if (_prevSentForward < 0f)
                        travelYaw = Math3D.WrapAngle(travelYaw + Math3D.Pi);
                    var err = Math3D.AngleDelta(_estimatedCameraYaw, travelYaw);
                    _estimatedCameraYaw = _hasEstimatedYaw
                        ? Math3D.WrapAngle(_estimatedCameraYaw + err * 0.45f)
                        : travelYaw;
                    _hasEstimatedYaw = true;
                }
            }
            if (!_hasEstimatedYaw)
            {
                _estimatedCameraYaw = snap.Player.FacingYaw;
                _hasEstimatedYaw = true;
            }
        }

        // Consume previous tick's sent input once so direct commands (attack/roll/estus) never replay stale mouse deltas!
        _prevSentMouseDx = 0f;
        _prevSentForward = 0f;
        _prevSentRight = 0f;
        _prevPos = pos;
        _hasPrevPos = true;
    }

    public ControlCommand SteerToward(
        GameSnapshot snap,
        Vec3 moveTarget,
        float dtSeconds,
        bool sprint = false,
        bool walkSlow = false,
        bool block = false,
        Vec3? lookTarget = null,
        bool enableAntiStuck = true)
    {
        var pos = snap.Player.Position;
        var now = snap.TimestampSeconds;

        // Anti-stuck detection while actively trying to move.
        // Pause progress tracking during locked character animations (bonfire lighting, door opening,
        // fog traversal, item pickup, Estus, hitstun, roll — AnimId > 0 except 900 sprint-exhaustion)
        // so lighting a bonfire or opening a door never triggers a false backward anti-stuck roll!
        var inLockedAnimation = (snap.Player.AnimId > 0 && snap.Player.AnimId != 900) || now < _suppressAntiStuckUntil;
        if (enableAntiStuck && !inLockedAnimation)
        {
            if (!_wasRequestingMove)
            {
                _progressAnchor = pos;
                _progressAnchorTime = now;
                _wasRequestingMove = true;
            }

            if (_unstuckRemaining > 0f)
            {
                _unstuckRemaining -= dtSeconds;
                var strongBack = _consecutiveUnstucks >= 2;
                var cmd = new ControlCommand
                {
                    MoveForward = strongBack ? -0.85f : -0.35f,
                    MoveRight = _unstuckDirection,
                    CameraDeltaX = _unstuckDirection * (strongBack ? 20f : 14f) * _mousePolarity,
                    TapRoll = _unstuckRemaining is > 0.48f and < 0.54f,
                };
                RecordSent(cmd);
                return cmd;
            }

            if (now - _progressAnchorTime >= 1.55)
            {
                var moved = pos.PlanarDistanceTo(_progressAnchor);
                _progressAnchor = pos;
                _progressAnchorTime = now;
                if (moved < 0.35f)
                {
                    _consecutiveUnstucks++;
                    _unstuckRemaining = _consecutiveUnstucks >= 2 ? 1.05f : 0.60f;
                    _unstuckDirection = -_unstuckDirection;
                    UnstuckCount++;
                }
                else
                {
                    _consecutiveUnstucks = 0;
                }
            }
        }
        else
        {
            _wasRequestingMove = false;
            _unstuckRemaining = 0f;
        }

        var moveYaw = Math3D.YawBetween(pos, moveTarget);
        var desiredCamYaw = lookTarget.HasValue
            ? Math3D.YawBetween(pos, lookTarget.Value)
            : moveYaw;

        var camErr = Math3D.AngleDelta(_estimatedCameraYaw, desiredCamYaw);
        var maxTurnRad = 4.2f * dtSeconds;
        var turnRad = Math3D.Clamp(camErr * 0.55f, -maxTurnRad, maxTurnRad);
        // Never send mouse horizontal deltas while Locked-On: in DSR mouse X can flick/switch lock-on targets!
        var mouseDx = !snap.Camera.IsLockedOn && MathF.Abs(camErr) > 0.03f
            ? turnRad * _pixelsPerRadian * _mousePolarity
            : 0f;

        var (localFwd, localRight) = Math3D.WorldDirToCameraLocal(moveYaw, _estimatedCameraYaw);

        // Snap small strafe noise to pure forward when aligned so sprinting stays fast and centered
        if (localFwd > 0.85f && MathF.Abs(localRight) < 0.25f)
        {
            localFwd = 1f;
            localRight = 0f;
        }

        // Sprint hysteresis (Schmitt trigger):
        // In Dark Souls 1, releasing Space briefly (< ~0.30s) and re-pressing Space while moving triggers an
        // accidental JUMP! Stop sprinting at Stamina <= 22 and hold off re-sprinting until Stamina recovers
        // to >= 62% of MaxStamina AND at least 0.55s has elapsed since stopping sprint.
        var resumeStaminaThreshold = Math.Max(45, (int)(snap.Player.MaxStamina * 0.62f));
        if (_sprintEngaged)
        {
            if (!sprint || localFwd < 0.30f || snap.Player.Stamina <= 22 || block || walkSlow)
            {
                _sprintEngaged = false;
                _sprintCooldownUntil = now + 0.55;
            }
        }
        else
        {
            if (sprint && !block && !walkSlow && localFwd > 0.55f
                && snap.Player.Stamina >= resumeStaminaThreshold
                && now >= _sprintCooldownUntil)
            {
                _sprintEngaged = true;
            }
        }
        var canSprint = _sprintEngaged;

        var result = new ControlCommand
        {
            MoveForward = localFwd,
            MoveRight = localRight,
            CameraDeltaX = mouseDx,
            Sprint = canSprint,
            WalkSlow = walkSlow,
            Block = block,
        };
        RecordSent(result);
        return result;
    }

    public ControlCommand FacePoint(GameSnapshot snap, Vec3 lookTarget, float dtSeconds, bool block = false)
    {
        _wasRequestingMove = false;
        if (_sprintEngaged)
        {
            _sprintEngaged = false;
            _sprintCooldownUntil = snap.TimestampSeconds + 0.55;
        }
        var desiredYaw = Math3D.YawBetween(snap.Player.Position, lookTarget);
        var camErr = Math3D.AngleDelta(_estimatedCameraYaw, desiredYaw);
        var maxTurnRad = 4.8f * dtSeconds;
        var turnRad = Math3D.Clamp(camErr * 0.65f, -maxTurnRad, maxTurnRad);
        var mouseDx = !snap.Camera.IsLockedOn && MathF.Abs(camErr) > 0.03f
            ? turnRad * _pixelsPerRadian * _mousePolarity
            : 0f;

        var result = new ControlCommand
        {
            CameraDeltaX = mouseDx,
            Block = block,
        };
        RecordSent(result);
        return result;
    }

    private void RecordSent(ControlCommand cmd)
    {
        _prevSentForward = cmd.MoveForward;
        _prevSentRight = cmd.MoveRight;
        _prevSentMouseDx = cmd.CameraDeltaX;
    }
}
