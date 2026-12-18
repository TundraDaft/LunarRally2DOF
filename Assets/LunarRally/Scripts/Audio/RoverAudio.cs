using UnityEngine;

namespace LunarRally
{
    /// <summary>
    /// Полностью процедурный звук: гул электромоторов, шипение ускорителя (синтез в
    /// OnAudioFilterRead) и короткие эффекты, сгенерированные при старте, — без аудио-файлов.
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public class RoverAudio : MonoBehaviour
    {
        [SerializeField] private RoverController rover;
        [SerializeField] private AudioSource sfxSource;
        [SerializeField, Range(0f, 1f)] private float engineVolume = 0.35f;
        [SerializeField, Range(0f, 1f)] private float sfxVolume = 0.8f;

        private const int SampleRate = 44100;

        private AudioClip _pickup, _goldPickup, _explosion, _thud, _alarm, _gameOver, _tick, _go;

        // Параметры синтеза (пишутся из главного потока, читаются аудио-потоком).
        private volatile float _frequency = 50f;
        private volatile float _volume;
        private volatile float _hiss;
        private int _outputRate = SampleRate;
        private double _phase1, _phase2;
        private float _lowpass, _hissLowpass;
        private uint _rng = 0x12345678;

        private void Awake()
        {
            _outputRate = AudioSettings.outputSampleRate;

            // Тихий зацикленный клип — чтобы источник «играл» и вызывался OnAudioFilterRead.
            var source = GetComponent<AudioSource>();
            source.clip = AudioClip.Create("Silence", SampleRate, 1, SampleRate, false);
            source.loop = true;
            source.spatialBlend = 0f;
            source.playOnAwake = true;
            source.Play();

            _pickup = Arpeggio("Pickup", new[] { 660f, 880f, 1320f }, 0.07f);
            _goldPickup = Arpeggio("GoldPickup", new[] { 660f, 880f, 1100f, 1320f, 1760f }, 0.06f);
            _explosion = Noise("Explosion", 1.4f, 9f, 0.08f);
            _thud = Thud("Thud", 0.35f, 55f);
            _alarm = Alarm("Alarm");
            _gameOver = Arpeggio("GameOver", new[] { 440f, 349f, 262f, 196f }, 0.18f);
            _tick = Arpeggio("Tick", new[] { 660f }, 0.1f);
            _go = Arpeggio("Go", new[] { 990f, 1320f }, 0.12f);
        }

        private void Update()
        {
            if (rover == null) return;
            var speed = rover.Speed01;
            _frequency = 38f + speed * 120f + rover.ThrottleApplied * 18f;
            _volume = engineVolume * Mathf.Clamp01(0.25f + speed * 0.6f + rover.ThrottleApplied * 0.4f);
            _hiss = rover.IsBoosting ? engineVolume * 0.9f : 0f;
        }

        public void PlayPickup(bool golden) => Play(golden ? _goldPickup : _pickup, 1f);
        public void PlayExplosion(float strength) => Play(_explosion, Mathf.Lerp(0.35f, 1f, strength));
        public void PlayThud(float strength) => Play(_thud, Mathf.Clamp01(strength));
        public void PlayAlarm() => Play(_alarm, 0.7f);
        public void PlayGameOver() => Play(_gameOver, 1f);
        public void PlayCountdown(bool go) => Play(go ? _go : _tick, 0.8f);

        private void Play(AudioClip clip, float volume)
        {
            if (sfxSource != null && clip != null) sfxSource.PlayOneShot(clip, volume * sfxVolume);
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            var f = _frequency;
            var v = _volume;
            var hiss = _hiss;
            var step1 = f / _outputRate;
            var step2 = f * 1.502 / _outputRate;

            for (var i = 0; i < data.Length; i += channels)
            {
                _phase1 = (_phase1 + step1) % 1.0;
                _phase2 = (_phase2 + step2) % 1.0;

                // Пила + квинта сквозь простой ФНЧ — «электромоторный» гул.
                var saw = (float)(_phase1 * 2.0 - 1.0) * 0.6f + (float)(_phase2 * 2.0 - 1.0) * 0.3f;
                _lowpass += (saw - _lowpass) * 0.08f;

                var noise = NextNoise();
                _hissLowpass += (noise - _hissLowpass) * 0.35f;

                var sample = _lowpass * v + _hissLowpass * hiss * 0.5f;
                for (var c = 0; c < channels; c++) data[i + c] = sample;
            }
        }

        private float NextNoise()
        {
            _rng ^= _rng << 13;
            _rng ^= _rng >> 17;
            _rng ^= _rng << 5;
            return (_rng / (float)uint.MaxValue) * 2f - 1f;
        }

        private static AudioClip Arpeggio(string name, float[] notes, float noteLength)
        {
            var perNote = (int)(SampleRate * noteLength);
            var data = new float[perNote * notes.Length + SampleRate / 5];
            for (var n = 0; n < notes.Length; n++)
            for (var i = 0; i < perNote * 3 && n * perNote + i < data.Length; i++)
            {
                var t = i / (float)SampleRate;
                var env = Mathf.Exp(-t * 14f);
                data[n * perNote + i] += Mathf.Sin(2f * Mathf.PI * notes[n] * t) * env * 0.35f;
            }

            return Make(name, data);
        }

        private static AudioClip Noise(string name, float length, float decay, float smoothing)
        {
            var data = new float[(int)(SampleRate * length)];
            var rng = new System.Random(7);
            float lp = 0f, rumble = 0f;
            for (var i = 0; i < data.Length; i++)
            {
                var t = i / (float)SampleRate;
                var env = Mathf.Exp(-t * decay * 0.5f) * Mathf.Clamp01(t * 200f);
                var n = (float)(rng.NextDouble() * 2.0 - 1.0);
                lp += (n - lp) * smoothing;
                rumble = Mathf.Sin(2f * Mathf.PI * Mathf.Lerp(70f, 30f, t / length) * t);
                data[i] = (lp * 2.2f + rumble * 0.5f) * env * 0.8f;
            }

            return Make(name, data);
        }

        private static AudioClip Thud(string name, float length, float frequency)
        {
            var data = new float[(int)(SampleRate * length)];
            for (var i = 0; i < data.Length; i++)
            {
                var t = i / (float)SampleRate;
                data[i] = Mathf.Sin(2f * Mathf.PI * frequency * t * (1f - t)) * Mathf.Exp(-t * 12f) * 0.9f;
            }

            return Make(name, data);
        }

        private static AudioClip Alarm(string name)
        {
            var data = new float[SampleRate];
            for (var i = 0; i < data.Length; i++)
            {
                var t = i / (float)SampleRate;
                var on = (int)(t * 6f) % 2 == 0 ? 1f : 0f;
                var f = on > 0 ? 880f : 0f;
                data[i] = Mathf.Sign(Mathf.Sin(2f * Mathf.PI * f * t)) * 0.18f * on * (1f - t);
            }

            return Make(name, data);
        }

        private static AudioClip Make(string name, float[] data)
        {
            var clip = AudioClip.Create(name, data.Length, 1, SampleRate, false);
            clip.SetData(data, 0);
            return clip;
        }
    }
}
