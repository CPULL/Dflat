# stbimages: PNG and JPEG images in memory

`import lib stbimages`, namespace `stb.images`.

The library reads and writes PNG and JPEG images in memory buffers (`arr<byte>`). It is the image codec of gfx: it implements the trait `ImageCodec` of gfx.core ([specs-gfx-core.md](../Gfx/specs-gfx-core.md) 2.5.1), so another library can replace it with the same interface.

## Credits

All the decoding and encoding is the work of **Sean Barrett** and the contributors of the stb libraries:

- **stb_image** 2.34, the image loader, by Sean Barrett and its many contributors (listed at the top of `stb_image.h`)
- **stb_image_write** 1.19, the image writer, by Sean Barrett, with the PNG and JPEG work of its contributors (listed in `stb_image_write.h`)
- Source: https://github.com/nothings/stb (http://nothings.org/stb)
- License: public domain (Unlicense) or MIT, at your choice. The full text is at the end of each header

The two headers are kept unchanged in `Native/`. This library only compiles them and gives them the interface of gfx: `Native/stbcodec.c` builds them (PNG and JPEG only, no file access) and adds the few calls the library uses; `Native/stbcodec.dfbind` binds them; `Code/lib.df` is the Dflat side. Its documentation (`///`) names the author too, so the credit shows in the editor.

## Layout

The layout of the libraries Json, Regex and Network:

- `spec-stbimages-lib.md`: this file
- `Native/`: `stb_image.h` and `stb_image_write.h` (unchanged), `stbcodec.c`, `stbcodec.dfbind` (the binding `stbcodec`, in the namespace `stb.images`), `build.ps1` (builds `win-x64/stbcodec.lib` and, with WSL, `linux-x64/libstbcodec.a`)
- `Code/`: `lib.df`, `stbimages.dsprj` (`name=stbimages`), `build.ps1` (builds the C side first, then `stbimages.dfpack`, which holds the binaries)
- `StbImagesExample/`: a picture made in code, written as PNG and JPEG, saved, read back and checked, then the two exceptions

The library needs gfx (`import lib gfx`): the trait, the class `Image` and the exceptions are of gfx.core. A program that uses it finds both through its `libdirs` (the example has the folders of both).

## Use

```
import lib gfx
import gfx.core
import lib stbimages
import stb.images

ImageCodec codec = StbImageCodec()
Image picture = codec.decode(File("me.png").readAll())    // PNG or JPEG, as RGBA8 straight pixels
arr<byte> png = codec.encodePng(picture)                  // the whole file, with the alpha
arr<byte> jpg = codec.encodeJpg(picture, 85)              // the whole file, without the alpha
File("me.jpg").writeAll(jpg)

picture.premultiply()                                     // for a texture of gfx (specs-gfx-core.md 2.5)
Texture face = ctx.loadTexture(picture.pixels, PixelFormat.Rgba8Srgb, picture.width, picture.height)
```

## StbImageCodec

```
public class StbImageCodec : ImageCodec {
  public StbImageCodec()
  replace fun ->Image decode(arr<byte> data)
  replace fun ->arr<byte> encodePng(Image image)
  replace fun ->arr<byte> encodeJpg(Image image, u8 quality = 90)
}
```

- A codec holds no state: one codec can serve the whole program, and its methods are `unrestricted` (the trait, 2.5.1), so a read-only reference calls them.
- `decode` reads PNG (every color type and bit depth stb_image reads; 16-bit channels are reduced to 8 bits) and JPEG (baseline and progressive; not the 12-bit and arithmetic coded ones). The result is always RGBA8: a gray image is spread on the three colors, an image without alpha gets 255. The other formats of stb_image (BMP, TGA, GIF, PSD, HDR, PIC, PNM) are not compiled in.
- A decode that fails raises `ImageDecodeException` (gfx.core) with the message `The image cannot be read: <reason of stb_image>` (`unknown image type`, `bad png sig`, `corrupt JPEG`...). Empty data gives `no data`.
- `encodePng` writes the four channels; the compression level is the default of stb_image_write (8).
- `encodeJpg` writes the three colors (JPEG has no alpha); `quality` is clamped to 1..100.
- An encode raises `ImageEncodeException` (gfx.core) when the image has a width or a height of 0, a size larger than the encoder takes (2147483647 a side), or `pixels` of a length other than `width * height * 4`; the message says which.
- The calls are thread-safe: the reason of a failure and the file being encoded are kept per thread in the C side.

## Notes

- stb_image is not hardened against hostile files (its own README says so): decode data of unknown origin with care.
- Not yet: the other formats of stb_image, writing BMP and TGA, the compression level of PNG.
