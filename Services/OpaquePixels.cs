namespace TDPdf.Services
{
    /// <summary>
    /// Turns a rendered page into plain opaque pixels for the printer. A page bitmap with an alpha
    /// channel reaches the driver as an image with transparency, even when every pixel is opaque, and
    /// some drivers print that as a black or missing area. Paper has no transparency, so a print job
    /// carries none.
    /// </summary>
    internal static class OpaquePixels
    {
        /// <summary>
        /// Blends BGRA pixels (straight alpha, as PDFium and Docnet return them) onto white, in place,
        /// and leaves every alpha at 255. This has to come before the alpha is dropped: a fully
        /// transparent pixel is stored as black, and dropping its alpha would print it black.
        /// </summary>
        internal static void FlattenOnWhite(byte[] bgra)
        {
            for (int i = 0; i + 3 < bgra.Length; i += 4)
            {
                int a = bgra[i + 3];
                if (a == 255) continue;
                int white = 255 * (255 - a) + 127;   // + 127 rounds the division to the nearest level
                bgra[i] = (byte)((bgra[i] * a + white) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + white) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + white) / 255);
                bgra[i + 3] = 255;
            }
        }

        /// <summary>
        /// Drops the alpha byte of every pixel. Packs to the front of the same buffer, because a page at
        /// print resolution is tens of megabytes; the BGR rows are 3 bytes a pixel with no padding, and
        /// what follows them is left over.
        /// </summary>
        internal static void PackBgr24(byte[] bgra)
        {
            for (int from = 0, to = 0; from + 3 < bgra.Length; from += 4, to += 3)
            {
                bgra[to] = bgra[from];
                bgra[to + 1] = bgra[from + 1];
                bgra[to + 2] = bgra[from + 2];
            }
        }
    }
}
