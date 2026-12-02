using System;

namespace TileDesk
{
    /// <summary>
    /// 一维二阶阻尼弹簧物理器（Semi-implicit Euler 子步积分，高帧率/低帧率表现完全一致）。
    /// 支持从 Win11 轻快回弹到灵动过冲的现代动效，静止后自动收敛并停止调度，保证空闲 0% CPU。
    /// </summary>
    public struct Spring1D
    {
        public float Value;
        public float Target;
        public float Velocity;
        public float Stiffness;    // 刚度 k（常用 220..520）
        public float DampingRatio; // 阻尼比 ζ（<1 弹性过冲，=1 临界阻尼，>1 过阻尼）

        public Spring1D(float initial, float stiffness = 360f, float dampingRatio = 0.78f)
        {
            Value = initial;
            Target = initial;
            Velocity = 0f;
            Stiffness = stiffness;
            DampingRatio = dampingRatio;
        }

        public bool IsActive =>
            Math.Abs(Target - Value) > 0.0008f || Math.Abs(Velocity) > 0.002f;

        public void Snap(float v)
        {
            Value = v;
            Target = v;
            Velocity = 0f;
        }

        public bool Step(float dt, bool enabled = true)
        {
            if (!enabled)
            {
                if (Math.Abs(Target - Value) <= 0.0001f && Velocity == 0f) return false;
                Value = Target;
                Velocity = 0f;
                return true;
            }
            if (!IsActive)
            {
                Value = Target;
                Velocity = 0f;
                return false;
            }

            if (dt <= 0f) dt = 0.008f;
            if (dt > 0.05f) dt = 0.05f;

            // 最多按 4ms 子步积分，保证高刚度弹簧绝对数值稳定
            float omega = (float)Math.Sqrt(Stiffness);
            float c = 2f * DampingRatio * omega;
            int steps = dt > 0.008f ? 2 : 1;
            float h = dt / steps;
            for (int i = 0; i < steps; i++)
            {
                float force = Stiffness * (Target - Value) - c * Velocity;
                Velocity += force * h;
                Value += Velocity * h;
            }

            if (Math.Abs(Target - Value) < 0.0008f && Math.Abs(Velocity) < 0.0025f)
            {
                Value = Target;
                Velocity = 0f;
            }
            return true;
        }
    }

    /// <summary>二维弹簧物理器（用于卡片网格自由让位、拖拽回弹与滑块平滑追踪）。</summary>
    public struct Spring2D
    {
        public Spring1D X;
        public Spring1D Y;

        public Spring2D(float x, float y, float stiffness = 300f, float dampingRatio = 0.74f)
        {
            X = new Spring1D(x, stiffness, dampingRatio);
            Y = new Spring1D(y, stiffness, dampingRatio);
        }

        public bool IsActive => X.IsActive || Y.IsActive;

        public void SetTarget(float tx, float ty) { X.Target = tx; Y.Target = ty; }

        public void Snap(float x, float y) { X.Snap(x); Y.Snap(y); }

        public bool Step(float dt, bool enabled = true)
        {
            bool a = X.Step(dt, enabled);
            bool b = Y.Step(dt, enabled);
            return a || b;
        }
    }

    internal static class Ease
    {
        public static float Clamp01(float t) => t < 0f ? 0f : (t > 1f ? 1f : t);

        public static float OutCubic(float t)
        {
            t = Clamp01(t);
            float u = 1f - t;
            return 1f - u * u * u;
        }

        public static float OutQuint(float t)
        {
            t = Clamp01(t);
            float u = 1f - t;
            return 1f - u * u * u * u * u;
        }

        public static float InOutCubic(float t)
        {
            t = Clamp01(t);
            return t < 0.5f ? 4f * t * t * t : 1f - (float)Math.Pow(-2f * t + 2f, 3) * 0.5f;
        }

        public static float InOutSine(float t)
        {
            t = Clamp01(t);
            return -(float)(Math.Cos(Math.PI * t) - 1.0) * 0.5f;
        }

        public static float Toward(float cur, float target, float ratePerSec, float dt)
        {
            if (ratePerSec <= 0f) return target;
            float k = 1f - (float)Math.Exp(-ratePerSec * dt);
            float v = cur + (target - cur) * k;
            return Math.Abs(target - v) < 0.0008f ? target : v;
        }
    }
}
