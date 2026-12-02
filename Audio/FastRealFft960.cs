namespace VoiceOnly.Audio;

/// <summary>
/// Computes zero-allocation 960-point real-to-complex forward and inverse Discrete Fourier Transforms
/// using a mixed-radix Cooley-Tukey decomposition (960 = 15 * 64).
/// </summary>
internal sealed class FastRealFft960
{
    const bool IsLogEnabled = true;
    const int N = 960;
    const int R1 = 15;
    const int R2 = 64;
    const int Bins = N / 2 + 1;

    readonly float[] _twiddleRe = new float[N];
    readonly float[] _twiddleIm = new float[N];
    readonly float[] _dft15Cos = new float[R1 * R1];
    readonly float[] _dft15Sin = new float[R1 * R1];
    readonly int[] _bitRev64 = new int[R2];
    readonly float[] _w64Re = new float[R2 / 2];
    readonly float[] _w64Im = new float[R2 / 2];

    readonly float[] _bufRe = new float[N];
    readonly float[] _bufIm = new float[N];
    readonly float[] _tmpRe = new float[N];
    readonly float[] _tmpIm = new float[N];

    /// <summary>Precomputes twiddle tables and bit-reversal indices for N = 960.</summary>
    public FastRealFft960()
    {
        for (int n1 = 0; n1 < R1; n1++)
        {
            for (int k2 = 0; k2 < R2; k2++)
            {
                double ang = -2.0 * Math.PI * n1 * k2 / N;
                _twiddleRe[n1 * R2 + k2] = (float)Math.Cos(ang);
                _twiddleIm[n1 * R2 + k2] = (float)Math.Sin(ang);
            }
        }

        for (int k1 = 0; k1 < R1; k1++)
        {
            for (int n1 = 0; n1 < R1; n1++)
            {
                double ang = -2.0 * Math.PI * k1 * n1 / R1;
                _dft15Cos[k1 * R1 + n1] = (float)Math.Cos(ang);
                _dft15Sin[k1 * R1 + n1] = (float)Math.Sin(ang);
            }
        }

        for (int i = 0; i < R2; i++)
        {
            int rev = 0;
            int x = i;
            for (int b = 0; b < 6; b++)
            {
                rev = (rev << 1) | (x & 1);
                x >>= 1;
            }
            _bitRev64[i] = rev;
        }

        for (int k = 0; k < R2 / 2; k++)
        {
            double ang = -2.0 * Math.PI * k / R2;
            _w64Re[k] = (float)Math.Cos(ang);
            _w64Im[k] = (float)Math.Sin(ang);
        }
    }

    /// <summary>Computes the 481-bin complex spectrum of a 960-sample real time-domain frame.</summary>
    /// <param name="input">Input real frame of length 960.</param>
    /// <param name="specOut">Output interleaved [Re, Im] buffer of length 962.</param>
    public void Forward(ReadOnlySpan<float> input, Span<float> specOut)
    {
        Span<float> cRe = stackalloc float[R2];
        Span<float> cIm = stackalloc float[R2];

        for (int n1 = 0; n1 < R1; n1++)
        {
            for (int n2 = 0; n2 < R2; n2++)
            {
                int rev = _bitRev64[n2];
                cRe[rev] = input[n2 * R1 + n1];
                cIm[rev] = 0f;
            }
            Fft64InPlace(cRe, cIm);
            int row = n1 * R2;
            for (int k2 = 0; k2 < R2; k2++)
            {
                float tr = _twiddleRe[row + k2];
                float ti = _twiddleIm[row + k2];
                float xr = cRe[k2];
                float xi = cIm[k2];
                _tmpRe[row + k2] = xr * tr - xi * ti;
                _tmpIm[row + k2] = xr * ti + xi * tr;
            }
        }

        for (int k1 = 0; k1 < R1; k1++)
        {
            int dftRow = k1 * R1;
            for (int k2 = 0; k2 < R2; k2++)
            {
                int k = k1 * R2 + k2;
                if (k >= Bins)
                    break;

                float sumRe = 0f;
                float sumIm = 0f;
                for (int n1 = 0; n1 < R1; n1++)
                {
                    float c = _dft15Cos[dftRow + n1];
                    float s = _dft15Sin[dftRow + n1];
                    int idx = n1 * R2 + k2;
                    float xr = _tmpRe[idx];
                    float xi = _tmpIm[idx];
                    sumRe += xr * c - xi * s;
                    sumIm += xr * s + xi * c;
                }
                specOut[2 * k] = sumRe;
                specOut[2 * k + 1] = sumIm;
            }
        }
    }

    /// <summary>Computes the 960-sample inverse real transform from a 481-bin conjugate-symmetric spectrum.</summary>
    /// <param name="specIn">Input interleaved [Re, Im] buffer of length 962.</param>
    /// <param name="timeOut">Output real frame of length 960.</param>
    public void Inverse(ReadOnlySpan<float> specIn, Span<float> timeOut)
    {
        for (int k = 0; k < Bins; k++)
        {
            _bufRe[k] = specIn[2 * k];
            _bufIm[k] = -specIn[2 * k + 1];
        }
        for (int k = Bins; k < N; k++)
        {
            int sym = N - k;
            _bufRe[k] = specIn[2 * sym];
            _bufIm[k] = specIn[2 * sym + 1];
        }

        Span<float> cRe = stackalloc float[R2];
        Span<float> cIm = stackalloc float[R2];

        for (int n1 = 0; n1 < R1; n1++)
        {
            for (int n2 = 0; n2 < R2; n2++)
            {
                int rev = _bitRev64[n2];
                int src = n2 * R1 + n1;
                cRe[rev] = _bufRe[src];
                cIm[rev] = _bufIm[src];
            }
            Fft64InPlace(cRe, cIm);
            int row = n1 * R2;
            for (int k2 = 0; k2 < R2; k2++)
            {
                float tr = _twiddleRe[row + k2];
                float ti = _twiddleIm[row + k2];
                float xr = cRe[k2];
                float xi = cIm[k2];
                _tmpRe[row + k2] = xr * tr - xi * ti;
                _tmpIm[row + k2] = xr * ti + xi * tr;
            }
        }

        const float invN = 1.0f / N;
        for (int k1 = 0; k1 < R1; k1++)
        {
            int dftRow = k1 * R1;
            for (int k2 = 0; k2 < R2; k2++)
            {
                int n = k1 * R2 + k2;
                float sumRe = 0f;
                for (int n1 = 0; n1 < R1; n1++)
                {
                    float c = _dft15Cos[dftRow + n1];
                    float s = _dft15Sin[dftRow + n1];
                    int idx = n1 * R2 + k2;
                    sumRe += _tmpRe[idx] * c - _tmpIm[idx] * s;
                }
                timeOut[n] = sumRe * invN;
            }
        }
    }

    void Fft64InPlace(Span<float> re, Span<float> im)
    {
        for (int len = 2; len <= R2; len <<= 1)
        {
            int half = len >> 1;
            int step = R2 / len;
            for (int i = 0; i < R2; i += len)
            {
                for (int j = 0; j < half; j++)
                {
                    float wr = _w64Re[j * step];
                    float wi = _w64Im[j * step];
                    int u = i + j;
                    int v = u + half;
                    float tr = re[v] * wr - im[v] * wi;
                    float ti = re[v] * wi + im[v] * wr;
                    re[v] = re[u] - tr;
                    im[v] = im[u] - ti;
                    re[u] += tr;
                    im[u] += ti;
                }
            }
        }
    }
}
