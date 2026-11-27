using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using Cthangover.Core.Factories.Impls;
using Cthangover.Core.Mods;
using Cthangover.Core.Mods.Providers;
using Cthangover.Core.Mods.Resolvers;
using Cthangover.Core.Mods.Testing;
using Cthangover.Core.Scenes.TscnBuild.ExtResourceBuilders;
using Cthangover.Core.Utils;
using Godot;

namespace Cthangover.Tools.RpgEditor.Tests.Palette
{
    /// <summary>CPU image loads keep ordinary overlay/ZIP precedence while transferring independent image ownership.</summary>
    public sealed class TextureUtilsImageTests
    {
        [ModTest("palette_images/owned_decode_zip_override_and_restore")]
        static void ZipOverride(ModTestContext ctx)
        {
            using var fixture = new EditorImageFixture(ctx.SandboxDir);
            using var original = TextureUtils.LoadImageFromModGroup("rpg_images", "cache_probe/red");
            ModAssert.NotNull(original, "folder image decodes through the group index");
            ModAssert.True(original.GetPixel(0, 0) == Colors.Red, "original folder pixels");
            var path = Path.Combine(ctx.SandboxDir, "images.zip");
            const string overlay = "editor_zip_image_fixture";
            try
            {
                using (var image = Image.CreateEmpty(128, 64, false, Image.Format.Rgba8))
                {
                    image.Fill(Colors.Blue);
                    image.FillRect(new Rect2I(0, 0, 64, 64), Colors.Transparent);
                    using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
                    using var stream = archive.CreateEntry("rpg_images/cache_probe/red.png").Open();
                    stream.Write(image.SavePngToBuffer());
                }

                using var provider = new ZipModFileProvider(path, overlay);
                ModOverlays.Mount(overlay, provider);
                try
                {
                    InvalidateFiles();
                    using var replacement = TextureUtils.LoadImageFromModGroup("rpg_images", "rpg_images/cache_probe/red.png");
                    ModAssert.Equal(128, replacement.GetWidth(), "ZIP overlay replaces the folder image");
                    ModAssert.True(replacement.GetPixel(127, 63) == Colors.Blue, "ZIP pixels decode correctly");
                    ModAssert.True(original.GetPixel(0, 0) == Colors.Red, "an earlier owned image stays independent");
                    using var thumbnails = new RpgEditorThumbnails();
                    thumbnails.SetVisible(new[] { fixture.Red });
                    var thumbnail = thumbnails.Get(fixture.Red);
                    ModAssert.Equal(56, thumbnail.GetWidth(), "a large source is reduced before GPU upload");
                    ModAssert.Equal(28, thumbnail.GetHeight(), "derived resize preserves source aspect");
                    ModAssert.Equal(56 * 28 * 4, thumbnails.CachedBytes, "the budget counts derived pixels only");
                    using var pixels = thumbnail.GetImage();
                    ModAssert.True(pixels.GetPixel(0, 0).A == 0, "resizing preserves the transparent source region");
                    ModAssert.True(pixels.GetPixel(55, 27) == Colors.Blue, "resizing preserves the opaque source region");
                }
                finally
                {
                    ModOverlays.Unmount(overlay);
                    InvalidateFiles();
                }

                using var restored = TextureUtils.LoadImageFromModGroup("rpg_images", "cache_probe/red");
                ModAssert.Equal(20, restored.GetWidth(), "unmount invalidation restores the folder source");
                ModAssert.True(restored.GetPixel(0, 0) == Colors.Red, "restored source pixels match");
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static void InvalidateFiles()
        {
            ModManager.Instance.GetResolver<FileListResolver>().ClearCache();
        }

        [ModTest("palette_images/png_and_dds_share_texture_and_pixel_contract")]
        static void Formats(ModTestContext context)
        {
            using var fixture = new EditorImageFixture(context.SandboxDir);
            using var source = Image.CreateEmpty(8, 4, false, Image.Format.Rgba8);
            source.Fill(Colors.Blue);
            source.FillRect(new Rect2I(0, 0, 4, 4), Colors.Transparent);
            var png = source.SavePngToBuffer();
            var dds = BlueDds();
            using var truncated = TextureImages.Decode(dds[..^1], ".dds", out var error, readable: true);
            ModAssert.Null(truncated, "A truncated BC block must not produce a readable pixel");
            ModAssert.Equal(Error.FileCorrupt, error, "A malformed DDS should have a decode diagnostic");
            var path = Path.Combine(context.SandboxDir, "equivalent-images.zip");
            const string overlay = "texture_formats_zip";
            const string name = "dds_contract_sample";
            const string preferred = "dds_contract_priority";
            try
            {
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    Write(zip, "backgrounds/" + name + ".png", png);
                    Write(zip, "backgrounds/" + name + ".dds", dds);
                    source.Fill(Colors.Red);
                    Write(zip, "backgrounds/" + preferred + ".png", source.SavePngToBuffer());
                    Write(zip, "backgrounds/" + preferred + ".dds", dds);
                    Write(zip, "rpg_images/cache_probe/red.dds", dds);
                    Write(zip, "rpg_images/cache_probe/red.png.8.baked.dds", dds);
                }
                using var provider = new ZipModFileProvider(path, overlay);
                ModOverlays.Mount(overlay, provider);
                try
                {
                    InvalidateFiles();
                    ModManager.Instance.GetResolver<TextureResolver>().ClearCache();
                    foreach (var extension in new[] { ".png", ".dds" })
                    {
                        var key = name + extension;
                        using var cpu = TextureUtils.LoadImageFromModGroup("backgrounds", key);
                        CheckPixels(cpu);
                        using var texture = TextureUtils.LoadFromModGroup("backgrounds", key);
                        CheckTexture(texture);
                        CheckTexture(Textures.Resolve(key));
                        CheckTexture(BackgroundFactory.Instance.Get(key));
                        using var sceneTexture = (Texture2D)new TextureExtResourceBuilder().Build(
                            extension == ".dds" ? dds : png, key);
                        CheckTexture(sceneTexture);
                    }
                    using var preferredCpu = TextureUtils.LoadImageFromModGroup("backgrounds", preferred);
                    CheckPixels(preferredCpu);
                    using var preferredTexture = TextureUtils.LoadFromModGroup("backgrounds", preferred);
                    CheckTexture(preferredTexture);
                    CheckTexture(Textures.Resolve(preferred));
                    CheckTexture(BackgroundFactory.Instance.Get(preferred));
                    using var namedPng = TextureUtils.LoadImageFromModGroup("backgrounds", preferred + ".png");
                    ModAssert.True(namedPng.GetPixel(6, 1).R > .95f, "An explicit filename still selects the red PNG");
                    using var replacement = TextureUtils.LoadImageFromModGroup("rpg_images", "cache_probe/red");
                    CheckPixels(replacement);
                    using var explicitPng = TextureUtils.LoadImageFromModGroup("rpg_images", "cache_probe/red.png");
                    ModAssert.Equal(20, explicitPng.GetWidth(), "An explicit PNG reference bypasses the DDS overlay and its sidecar");
                }
                finally
                {
                    ModOverlays.Unmount(overlay);
                    ModManager.Instance.GetResolver<TextureResolver>().ClearCache();
                    InvalidateFiles();
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static void CheckTexture(Texture2D texture)
        {
            ModAssert.NotNull(texture, "The renderer received the referenced image");
            using var pixels = texture.GetImage();
            ModAssert.Equal(Error.Ok, TextureImages.MakeReadable(pixels), "The renderer image has readable pixels");
            CheckPixels(pixels);
        }

        private static void CheckPixels(Image pixels)
        {
            ModAssert.NotNull(pixels, "The logical texture yields a CPU image");
            ModAssert.Equal(new Vector2I(8, 4), pixels.GetSize(), "Both image files represent the same two blocks");
            ModAssert.True(pixels.GetPixel(1, 1).A < .02f, "The empty region stays transparent");
            var opaque = pixels.GetPixel(6, 1);
            ModAssert.True(opaque.A > .98f && opaque.B > .95f && opaque.R < .05f,
                "The marked region contains an opaque blue pixel");
        }

        private static void Write(ZipArchive zip, string path, byte[] data)
        {
            using var stream = zip.CreateEntry(path).Open();
            stream.Write(data);
        }

        // Two BC3 blocks. Each block selects its first colour and alpha endpoint.
        private static byte[] BlueDds()
        {
            var bytes = new byte[160];
            WriteDdsWord(bytes, 0, 0x20534444);
            WriteDdsWord(bytes, 4, 124);
            WriteDdsWord(bytes, 8, 0x81007);
            WriteDdsWord(bytes, 12, 4);
            WriteDdsWord(bytes, 16, 8);
            WriteDdsWord(bytes, 20, 32);
            WriteDdsWord(bytes, 76, 32);
            WriteDdsWord(bytes, 80, 4);
            WriteDdsWord(bytes, 84, 0x35545844);
            WriteDdsWord(bytes, 108, 0x1000);
            bytes[136] = 0x1f;
            bytes[144] = 255;
            bytes[152] = 0x1f;
            return bytes;
        }

        private static void WriteDdsWord(byte[] bytes, int offset, uint value)
            => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    }
}
