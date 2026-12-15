# Upstream provenance

- Repository: https://github.com/yokkenUA/RunecraftHelper
- Imported commit: `ffb2a9817f9b0a8007f1240b2348ab8e3b49c01f`
- Imported tree: `b0bb8ce6d212e9b0e5f6557cda9f0abc26da4bf1`
- Imported: 2026-09-03
- Updated through: `96c34491340555ba0a97a19bf77a90ea79f8eabb` (PoE2 1.0)
- Updated upstream tree: `088fbccaf7d5a10d8c11c4f835ffafc22d90f154`

The upstream repository contained no license file at the imported commit. Keep this adaptation private and do not redistribute it without obtaining appropriate permission from the upstream author.

Local adaptation removes the embedded poe.ninja fetch/cache/league stack and consumes the host-wide `GameHelper.Plugin.Price.PriceProviderRegistry`, currently owned by NinjaPricer.
