using System;

namespace RemoteTalk
{
    public static class AtvvProtocol
    {
        public static readonly Guid ServiceUuid = new Guid("AB5E0001-5A21-4F05-BC7D-AF01F617B664");
        public static readonly Guid TxUuid = new Guid("AB5E0002-5A21-4F05-BC7D-AF01F617B664");
        public static readonly Guid RxUuid = new Guid("AB5E0003-5A21-4F05-BC7D-AF01F617B664");
        public static readonly Guid CtlUuid = new Guid("AB5E0004-5A21-4F05-BC7D-AF01F617B664");

        public static byte[] BuildGetCapsCommand()
        {
            return new byte[] { 0x0A, 0x01, 0x00, 0x00, 0x03, 0x03 };
        }

        public static byte[] BuildMicOpenCommand()
        {
            return new byte[] { 0x0C, 0x00 };
        }

        public static byte[] BuildMicExtendCommand(byte streamId)
        {
            return new byte[] { 0x0E, streamId };
        }

        public static byte[] BuildMicCloseCommand(byte streamId)
        {
            return new byte[] { 0x0D, streamId };
        }

        // CTL 0x0B: capability response; big-endian frame length at d[5]d[6]
        public static bool TryParseCapsFrameSize(byte[] data, out int frameSize)
        {
            frameSize = 160;
            if (data == null || data.Length < 7 || data[0] != 0x0B)
            {
                return false;
            }
            int fs = (data[5] << 8) | data[6];
            if (fs <= 0)
            {
                return false;
            }
            if (fs > 512)
            {
                fs = 512;
            }
            frameSize = fs;
            return true;
        }

        // CTL 0x0A: ADPCM decoder state sync; big-endian int16 predictor at d[4]d[5], step index at d[6]
        public static bool TryParseAudioSync(byte[] data, out int predictor, out int stepIndex)
        {
            predictor = 0;
            stepIndex = 0;
            if (data == null || data.Length < 7 || data[0] != 0x0A)
            {
                return false;
            }
            short pred = (short)((data[4] << 8) | data[5]);
            int idx = data[6];
            if (idx > 88)
            {
                idx = 88;
            }
            predictor = pred;
            stepIndex = idx;
            return true;
        }

        // CTL 0x04: AUDIO_START; ATVV v1.0 carries codec at d[2]==0x02 and streamID at d[3]
        public static bool TryParseAudioStartStreamId(byte[] data, out byte streamId)
        {
            streamId = 0;
            if (data == null || data.Length < 4 || data[0] != 0x04 || data[2] != 0x02)
            {
                return false;
            }
            streamId = data[3];
            return true;
        }
    }

    // Standard IMA/DVI ADPCM decoder (16 kHz mono). Google G9N9N uses high-nibble-first.
    public sealed class ImaAdpcmDecoder
    {
        private static readonly int[] StepTable = new int[]
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
            34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
            157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544,
            598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707,
            1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871,
            5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
            15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        };

        private static readonly int[] IndexTable = new int[]
        {
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        };

        public int Predictor { get; private set; }
        public int StepIndex { get; private set; }
        public bool HighNibbleFirst { get; set; }

        public ImaAdpcmDecoder()
        {
            HighNibbleFirst = true;
            Reset();
        }

        public void Reset()
        {
            Predictor = 0;
            StepIndex = 0;
        }

        public void Sync(int predictor, int stepIndex)
        {
            if (predictor < -32768) predictor = -32768;
            if (predictor > 32767) predictor = 32767;
            if (stepIndex < 0) stepIndex = 0;
            if (stepIndex > 88) stepIndex = 88;
            Predictor = predictor;
            StepIndex = stepIndex;
        }

        private float DecodeNibble(int nibble)
        {
            int n = nibble & 0x0F;
            int step = StepTable[StepIndex];
            int diff = step >> 3;
            if ((n & 4) != 0) diff += step;
            if ((n & 2) != 0) diff += step >> 1;
            if ((n & 1) != 0) diff += step >> 2;

            int pred = Predictor + ((n & 8) != 0 ? -diff : diff);
            if (pred < -32768) pred = -32768;
            if (pred > 32767) pred = 32767;
            Predictor = pred;

            int idx = StepIndex + IndexTable[n];
            if (idx < 0) idx = 0;
            if (idx > 88) idx = 88;
            StepIndex = idx;

            return pred / 32768.0f;
        }

        public float[] Decode(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0)
            {
                return new float[0];
            }
            float[] samples = new float[count * 2];
            int pos = 0;
            for (int i = 0; i < count; i++)
            {
                byte b = data[offset + i];
                if (HighNibbleFirst)
                {
                    samples[pos++] = DecodeNibble((b >> 4) & 0x0F);
                    samples[pos++] = DecodeNibble(b & 0x0F);
                }
                else
                {
                    samples[pos++] = DecodeNibble(b & 0x0F);
                    samples[pos++] = DecodeNibble((b >> 4) & 0x0F);
                }
            }
            return samples;
        }
    }

    public sealed class BiquadFilter
    {
        private float _b0 = 1f;
        private float _b1 = 0f;
        private float _b2 = 0f;
        private float _a1 = 0f;
        private float _a2 = 0f;
        private float _z1 = 0f;
        private float _z2 = 0f;

        public void Reset()
        {
            _z1 = 0f;
            _z2 = 0f;
        }

        public float Process(float x)
        {
            float y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }

        public static BiquadFilter CreateHighPass(float f0, float sampleRate, float q)
        {
            double w = 2.0 * Math.PI * f0 / sampleRate;
            double cw = Math.Cos(w);
            double al = Math.Sin(w) / (2.0 * q);
            double a0 = 1.0 + al;

            BiquadFilter f = new BiquadFilter();
            f._b0 = (float)((1.0 + cw) / 2.0 / a0);
            f._b1 = (float)(-(1.0 + cw) / a0);
            f._b2 = (float)((1.0 + cw) / 2.0 / a0);
            f._a1 = (float)(-2.0 * cw / a0);
            f._a2 = (float)((1.0 - al) / a0);
            return f;
        }
    }

    public sealed class VoiceDsp
    {
        private readonly BiquadFilter _highPass = BiquadFilter.CreateHighPass(80f, 16000f, 0.707f);
        private float _gain = 4.0f;
        private float _peak = 0f;

        public float Gain
        {
            get { return _gain; }
            set
            {
                if (value < 1.0f) _gain = 1.0f;
                else if (value > 8.0f) _gain = 8.0f;
                else _gain = value;
            }
        }

        public void Reset()
        {
            _highPass.Reset();
            _peak = 0f;
        }

        public short[] ProcessToPcm16(float[] samples, out float peakLevel)
        {
            peakLevel = 0f;
            if (samples == null || samples.Length == 0)
            {
                return new short[0];
            }
            short[] pcm = new short[samples.Length];
            float maxAbs = 0f;

            for (int i = 0; i < samples.Length; i++)
            {
                float s = samples[i];
                if (float.IsNaN(s) || float.IsInfinity(s))
                {
                    s = 0f;
                }
                float x = _highPass.Process(s) * _gain;
                float ax = Math.Abs(x);
                float decayed = _peak * 0.9995f;
                _peak = ax > decayed ? ax : decayed;

                float denom = _peak > 0.000001f ? _peak : 0.000001f;
                float atten = 0.95f / denom;
                if (atten > 1.0f)
                {
                    atten = 1.0f;
                }

                float y = x * atten;
                float ay = Math.Abs(y);
                if (ay > maxAbs)
                {
                    maxAbs = ay;
                }

                int iv = (int)Math.Round(y * 32767.0f);
                if (iv < -32768) iv = -32768;
                if (iv > 32767) iv = 32767;
                pcm[i] = (short)iv;
            }

            if (maxAbs > 1.0f) maxAbs = 1.0f;
            peakLevel = maxAbs;
            return pcm;
        }
    }
}
