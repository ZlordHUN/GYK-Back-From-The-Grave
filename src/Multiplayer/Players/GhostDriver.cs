using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Handles smooth interpolation of remote player movement.
    /// Uses time-synchronized playback with interpolation delay for smooth visuals.
    /// Includes Hermite spline interpolation, adaptive jitter buffer,
    /// walk-speed-clamped extrapolation, and velocity-based smoothing.
    /// </summary>
    public class GhostDriver : MonoBehaviour
    {
        // Whether to use local position instead of world position
        private bool useLocalPosition = false;
        
        // Cached transform reference
        private Transform _transform;
        
        // Sample structure for position history
        private struct Sample
        {
            public float time;
            public Vector2 position;
            public Vector2 velocity;
        }
        
        // Configuration constants
        private const float MIN_INTERP_DELAY = 0.050f;  // 50ms minimum jitter buffer
        private const float MAX_INTERP_DELAY = 0.200f;  // 200ms maximum jitter buffer
        private const float DEFAULT_INTERP_DELAY = 0.100f; // 100ms initial value
        private const float MAX_EXTRAP_SEC = 0.15f;     // Maximum extrapolation time
        // Movement packets carry Transform coordinates/velocities. Graveyard Keeper's
        // movement speed is expressed in game units and multiplied by 96 before MovePosition.
        private const float WORLD_UNITS_PER_GAME_UNIT = 96f;
        private const float SNAP_DIST = 6f * WORLD_UNITS_PER_GAME_UNIT;
        private const float SMOOTH_TIME = 0.06f;        // SmoothDamp time (matched to original GYKMP)
        private const int MAX_SAMPLES = 32;             // Maximum position samples to keep
        private const float MAX_WALK_SPEED = 5f * WORLD_UNITS_PER_GAME_UNIT;
        private const float JITTER_ADAPT_RATE = 0.05f;  // How fast the jitter buffer adapts (per packet)
        
        // Adaptive jitter buffer state
        private float _interpDelay = DEFAULT_INTERP_DELAY;
        private float _jitterEstimate;                   // Exponential moving average of inter-packet jitter
        private float _lastPacketArrivalTime;            // Local time of last packet arrival
        private float _lastPacketInterval;               // Previous inter-packet interval for jitter calc
        private float _lastAcceptedLocalTime;            // Also includes equal-time coalescing
        
        // Time offset tracking
        private bool _hasTimeOffset;
        private bool _usesSenderTime;
        private float _timeOffset;
        private float _offsetLerpRate = 0.1f;
        
        // Position history buffer
        private readonly List<Sample> _buffer = new List<Sample>(MAX_SAMPLES);
        
        // Smoothing velocity
        private Vector2 _smoothVelocity;
        
        // Flag to enable/disable the driver
        private bool _isEnabled = false;
        
        private void Awake()
        {
            _transform = transform;
        }
        
        /// <summary>
        /// Enable the ghost driver
        /// </summary>
        public void Enable()
        {
            _isEnabled = true;
            ResetPlaybackHistory();
            CoopMod.Logger.LogDebug("[GhostDriver] Enabled");
        }
        
        /// <summary>
        /// Disable the ghost driver
        /// </summary>
        public void Disable()
        {
            _isEnabled = false;
            ResetPlaybackHistory();
            CoopMod.Logger.LogDebug("[GhostDriver] Disabled");
        }
        
        /// <summary>
        /// Check if driver is enabled
        /// </summary>
        public bool IsEnabled => _isEnabled;
        
        /// <summary>
        /// Push a new position snapshot received from the network.
        /// Uses realtimeSinceStartup for monotonic timing (unaffected by Time.timeScale/pauses).
        /// An explicitly supplied zero velocity means stopped, not missing.
        /// </summary>
        /// <param name="position">The position received</param>
        /// <param name="velocity">Velocity supplied by the sender, including zero when stopped.</param>
        /// <param name="hostTime">The host's Time.realtimeSinceStartup when captured (or -1 for local time)</param>
        public void PushSnapshot(Vector2 position, Vector2 velocity, float hostTime = -1f)
        {
            PushSnapshot(position, velocity, true, hostTime);
        }

        private void PushSnapshot(Vector2 position, Vector2 velocity, bool hasVelocity, float hostTime)
        {
            if (!_isEnabled || !Finite(position) || (hasVelocity && !Finite(velocity)) || !Finite(hostTime)) return;
            float localTime = Time.realtimeSinceStartup;
            if (!Finite(localTime) || localTime < 0f) return;
            bool usesSenderTime = hostTime >= 0f;
            float snapshotTime = usesSenderTime ? hostTime : localTime;
            // This is an interpolation-history guard, not a network sequence.
            // Do not mix optional local-time and sender-time APIs within a history.
            if (_hasTimeOffset && (_usesSenderTime != usesSenderTime || localTime < _lastAcceptedLocalTime)) return;
            bool replace = false;
            if (_buffer.Count > 0)
            {
                float previousTime = _buffer[_buffer.Count - 1].time;
                if (snapshotTime < previousTime) return;
                replace = snapshotTime == previousTime;
            }

            if (!hasVelocity)
            {
                velocity = Vector2.zero;
                // Equal-time samples share one endpoint. Derive a missing
                // tangent from the previous DISTINCT time, never a tiny fake dt.
                int previousIndex = _buffer.Count - (replace ? 2 : 1);
                if (previousIndex >= 0)
                {
                    var previous = _buffer[previousIndex];
                    double span = (double)snapshotTime - previous.time;
                    velocity = new Vector2((float)(((double)position.x - previous.position.x) / span),
                        (float)(((double)position.y - previous.position.y) / span));
                    if (!Finite(velocity)) return;
                }
            }

            var sample = new Sample { time = snapshotTime, position = position, velocity = velocity };
            if (replace)
            {
                // Unity can produce multiple sends in one frame. Keep the latest
                // endpoint (especially an explicit stop), without treating it as
                // another timing sample or growing a zero-duration spline segment.
                _buffer[_buffer.Count - 1] = sample;
                _lastAcceptedLocalTime = localTime;
                return;
            }

            // Prepare timing candidates before changing any receiver state, so
            // rejected arithmetic cannot poison later valid playback.
            float jitterEstimate = _jitterEstimate, interpDelay = _interpDelay, lastInterval = _lastPacketInterval;
            if (_hasTimeOffset)
            {
                float interval = localTime - _lastPacketArrivalTime;
                if (_lastPacketInterval > 0f)
                {
                    float jitter = Mathf.Abs(interval - _lastPacketInterval);
                    float alpha = jitter > _jitterEstimate ? 0.3f : JITTER_ADAPT_RATE;
                    jitterEstimate = Mathf.Lerp(_jitterEstimate, jitter, alpha);
                    float targetDelay = (float)System.Math.Max(MIN_INTERP_DELAY,
                        System.Math.Min(MAX_INTERP_DELAY, (double)jitterEstimate * 2d));
                    interpDelay = Mathf.Lerp(_interpDelay, targetDelay, JITTER_ADAPT_RATE);
                }
                lastInterval = interval;
            }
            double desiredOffset = (double)snapshotTime - localTime;
            float offset = (float)(_hasTimeOffset
                ? _timeOffset + (desiredOffset - _timeOffset) * _offsetLerpRate : desiredOffset);
            if (!Finite(jitterEstimate) || !Finite(interpDelay) || !Finite(lastInterval) || !Finite(offset)) return;

            _jitterEstimate = jitterEstimate;
            _interpDelay = interpDelay;
            _lastPacketInterval = lastInterval;
            _lastPacketArrivalTime = localTime;
            _lastAcceptedLocalTime = localTime;
            _timeOffset = offset;
            _hasTimeOffset = true;
            _usesSenderTime = usesSenderTime;
            _buffer.Add(sample);
            
            // Keep buffer from growing too large
            if (_buffer.Count > MAX_SAMPLES)
            {
                _buffer.RemoveAt(0);
            }
        }
        
        /// <summary>
        /// Push a snapshot without explicit velocity (computed from position deltas)
        /// </summary>
        public void PushSnapshot(Vector2 position, float hostTime = -1f)
        {
            PushSnapshot(position, Vector2.zero, false, hostTime);
        }
        
        /// <summary>
        /// Push a snapshot using Vector3 (z is ignored), with velocity
        /// </summary>
        public void PushSnapshot(Vector3 position, Vector2 velocity, float hostTime = -1f)
        {
            if (!Finite(position)) return;
            PushSnapshot(new Vector2(position.x, position.y), velocity, hostTime);
        }
        
        /// <summary>
        /// Push a snapshot using Vector3 (z is ignored), no velocity
        /// </summary>
        public void PushSnapshot(Vector3 position, float hostTime = -1f)
        {
            if (!Finite(position)) return;
            PushSnapshot(new Vector2(position.x, position.y), Vector2.zero, false, hostTime);
        }
        
        private void Update()
        {
            if (!_isEnabled || _transform == null || !_hasTimeOffset || _buffer.Count == 0)
                return;

            float localTime = Time.realtimeSinceStartup, deltaTime = Time.unscaledDeltaTime;
            // No elapsed render time means no movement. Unity's SmoothDamp
            // may divide by deltaTime on its overshoot path.
            if (!Finite(localTime) || localTime < _lastAcceptedLocalTime || !Finite(deltaTime) || deltaTime <= 0f) return;
            Vector3 currentPos = useLocalPosition ? _transform.localPosition : _transform.position;
            if (!Finite(currentPos)) return;
            
            // Calculate the playback time using realtimeSinceStartup (monotonic, pause-safe)
            // Uses adaptive jitter buffer delay instead of fixed 100ms
            double playbackTime = (double)localTime + _timeOffset - _interpDelay;
            
            // Remove old samples that are too far in the past
            while (_buffer.Count >= 2 && _buffer[1].time < playbackTime - 1.0f)
            {
                _buffer.RemoveAt(0);
            }
            
            // Find the target position through interpolation or extrapolation
            Vector2 targetPos;
            
            // Find the first sample that's at or after playback time
            int indexAfter = -1;
            for (int i = 0; i < _buffer.Count; i++)
            {
                if (_buffer[i].time >= playbackTime)
                {
                    indexAfter = i;
                    break;
                }
            }
            
            if (indexAfter == 0)
            {
                // Playback has not reached the retained history yet. Holding
                // its first point avoids jumping to the newest point then back.
                targetPos = _buffer[0].position;
            }
            else if (indexAfter < 0)
            {
                // No future sample found - extrapolate from the last sample
                // Clamp velocity to max walk speed to prevent overshoot from bad data
                var lastSample = _buffer[_buffer.Count - 1];
                float dt = (float)System.Math.Max(0d, System.Math.Min(MAX_EXTRAP_SEC, playbackTime - lastSample.time));
                Vector2 clampedVelocity = Vector2.ClampMagnitude(lastSample.velocity, MAX_WALK_SPEED);
                targetPos = lastSample.position + clampedVelocity * dt;
            }
            else
            {
                // Interpolate between two samples using cubic Hermite spline
                // This uses both position AND velocity at each keyframe for C1-continuous curves
                var s0 = _buffer[indexAfter - 1];
                var s1 = _buffer[indexAfter];
                double span = (double)s1.time - s0.time;
                float t = Mathf.Clamp01((float)((playbackTime - s0.time) / span));
                targetPos = HermiteInterpolate(s0.position, s0.velocity, s1.position, s1.velocity, span, t);
            }
            if (!Finite(targetPos)) return;
            Vector3 targetPos3D = new Vector3(targetPos.x, targetPos.y, currentPos.z);
            
            // If too far away, snap immediately
            if ((currentPos - targetPos3D).sqrMagnitude > SNAP_DIST * SNAP_DIST)
            {
                if (useLocalPosition)
                    _transform.localPosition = targetPos3D;
                else
                    _transform.position = targetPos3D;
                
                _smoothVelocity = Vector2.zero;
                return;
            }
            
            // Distance-adaptive SmoothDamp: use shorter smooth time when far behind
            // to recover quickly from jitter spikes, normal smooth time for close tracking
            float distToTarget = Vector2.Distance(new Vector2(currentPos.x, currentPos.y), targetPos);
            float adaptiveSmoothTime = distToTarget > 1f 
                ? Mathf.Lerp(SMOOTH_TIME, 0.01f, Mathf.Clamp01((distToTarget - 1f) / 2f))
                : SMOOTH_TIME;
            
            // Smooth movement using SmoothDamp with unscaledDeltaTime
            // (unscaled so ghost keeps moving during timeScale changes / pauses)
            Vector2 smoothVelocity = _smoothVelocity;
            Vector2 smoothedPos = Vector2.SmoothDamp(
                new Vector2(currentPos.x, currentPos.y),
                targetPos,
                ref smoothVelocity,
                adaptiveSmoothTime,
                Mathf.Infinity,
                deltaTime
            );
            if (!Finite(smoothedPos) || !Finite(smoothVelocity)) return;
            _smoothVelocity = smoothVelocity;
            
            Vector3 finalPos = new Vector3(smoothedPos.x, smoothedPos.y, currentPos.z);
            
            if (useLocalPosition)
                _transform.localPosition = finalPos;
            else
                _transform.position = finalPos;
        }
        
        /// <summary>
        /// Cubic Hermite spline interpolation between two points with tangents.
        /// Produces C1-continuous curves (smooth position AND velocity).
        /// p0/p1 = positions, v0/v1 = velocities, t = [0,1]. Double
        /// intermediates avoid overflowing otherwise finite native float inputs.
        /// </summary>
        private static Vector2 HermiteInterpolate(Vector2 p0, Vector2 v0, Vector2 p1, Vector2 v1, double span, float t)
        {
            double t2 = (double)t * t;
            double t3 = t2 * t;
            
            // Hermite basis functions
            double h00 = 2d * t3 - 3d * t2 + 1d;
            double h10 = t3 - 2d * t2 + t;
            double h01 = -2d * t3 + 3d * t2;
            double h11 = t3 - t2;
            return new Vector2((float)(h00 * p0.x + h10 * v0.x * span + h01 * p1.x + h11 * v1.x * span),
                (float)(h00 * p0.y + h10 * v0.y * span + h01 * p1.y + h11 * v1.y * span));
        }
        
        /// <summary>
        /// Force an immediate position update (bypasses interpolation)
        /// </summary>
        public void ForcePosition(Vector3 position)
        {
            if (!Finite(position)) return;
            if (_transform != null)
            {
                if (useLocalPosition)
                    _transform.localPosition = position;
                else
                    _transform.position = position;
            }
            
            ResetPlaybackHistory();
        }

        private void ResetPlaybackHistory()
        {
            _buffer.Clear();
            _hasTimeOffset = false;
            _usesSenderTime = false;
            _timeOffset = 0f;
            _smoothVelocity = Vector2.zero;
            _interpDelay = DEFAULT_INTERP_DELAY;
            _jitterEstimate = 0f;
            _lastPacketArrivalTime = 0f;
            _lastPacketInterval = 0f;
            _lastAcceptedLocalTime = 0f;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Finite(Vector2 value) => Finite(value.x) && Finite(value.y);
        private static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
        
        /// <summary>
        /// Get current target position (for debugging)
        /// </summary>
        public Vector3 GetTargetPosition()
        {
            if (_buffer.Count == 0)
                return _transform != null ? _transform.position : Vector3.zero;
            
            return new Vector3(_buffer[_buffer.Count - 1].position.x, _buffer[_buffer.Count - 1].position.y, 0);
        }
    }
}
