# S00 published SmartPipe 2.2.1 baseline

On 5 December 2026 the release owner approved the published 2.2.1 packages as
comparators for SmartPipe 2.3.0 and approved the one-time SemVer exception for the
2.2.x to 2.3.0 transition. The verified source reference is
`693b04e5f2a7e63344eaa092b29c398478cf41e7`. The version policy defines the
scope of the exception. [Version policy](../../../VERSIONING.md)

## Evidence

- NuGet V3 supplied all 20 `.nupkg` files, and `dotnet nuget verify --all`
  verified their NuGet repository signatures. The archived nuspec identities,
  versions and repository commits matched the expected package set and source SHA.
- The 20 packed nuspecs contained 39 internal dependency edges consistent with
  `eng/package-graph.json`. A consumer restored all 20 package identities from
  the archived set into a fresh cache, repeated restore in locked mode, and
  built and ran the `core-direct` program in Release.
- The NuGet V2 symbol package endpoint supplied all 20 `.snupkg` files. Every
  archived portable PDB matched the CodeView identity and deterministic PDB
  checksum embedded in its package DLL. All 20 PDBs contained Source Link
  mappings at the expected source SHA.
- Direct PDB requests to the NuGet debugger symbol server encountered the
  environment proxy's HTTP 403. The PDB results come from the downloaded symbol
  archives.
- GitHub returned 404 for the `v2.2.1` release and publish run `38451891640`
  and its artifact listing. The remote does not advertise a `v2.2.1` tag. The
  original producer archives remain unavailable for payload comparison.

The approved comparators are the published bytes identified below. This approval
supports candidate compatibility work. Original producer equivalence and release
publication have separate acceptance criteria.

## Published archive SHA-256

| Package | `.nupkg` | `.snupkg` |
| --- | --- | --- |
| `SmartPipe.Core` | `ad7934c93be25a5405dfbf0eb7ba805effc313e3759d54377f584af8942a25f9` | `95a3ad201e7f41f57f85de3c2f7f7527518c04db0a0a7e3231c9de1b5511ae6e` |
| `SmartPipe.Extensions.Channels` | `879958e00cc36522aaf235c4bff99619f31810189ff3779d8a58f984485d8908` | `5ea3f49e2d7cd6552c02145d2c88948e3251fe2df17ccd4074c2ebce9baa67a5` |
| `SmartPipe.Extensions.Transforms` | `1dd7c2f36780adaa043245428f747f3196f549da5dfecbbf94625fd37eb162fb` | `5f6fe0d23b2ca8c0c025137115c935c6fc13f0ca5586ea7f291c757dbe8f6b27` |
| `SmartPipe.Extensions.Logging` | `ad41979531a4da31f4f780be2c79938c1abded169d013a8f746f31dbbbebe1e8` | `b2215e56feb8c2fde8681e5b4b5f630c34087a555fcaeed9abab8aa764934a18` |
| `SmartPipe.Extensions.Json` | `07d35329af12c733423cc9dd8981a6b0b8838822c8f80bbd2d6597bbd479d190` | `17313771be30a5dc2c1734d00e46110e65bcfe02b25ff1918bbfc568894df964` |
| `SmartPipe.Extensions.Csv` | `92e911a83db30d495bebf37519c27a1413f43d74027e3049abf7bda9e2bc5075` | `ba9ec2e5a0d052b5d686d7ae560270c496dc0c7a8590d18fd9af3480215d5fa0` |
| `SmartPipe.Extensions.Dapper` | `5307ff3191a28771dc2f04c6da07da5c557bd21ed978271fd01cbc675c58b8f8` | `39733d4cbdc32000ed92734b109f488ecc4fc556fe56baddb5ce48ad73f82cf2` |
| `SmartPipe.Extensions.EntityFrameworkCore` | `797e31fe38452766128449356953a0369041498c88b46d86ad93f1c299f7d859` | `ad94bf73294e6078fb0e0810508adc41187a0556cd160ca131abb20fa879dc98` |
| `SmartPipe.Extensions.Mapster` | `90b6a816cb763b8e04d0b45fc8364c6657a54f5ceb77692db80d6ea494e5a8bc` | `18c7e2689e52c6c52aa3e2c1ae103df7aa1df6cd441a3c8bd79a6060001e17d6` |
| `SmartPipe.Extensions.Polly` | `2ce227ddbd5eac01f52786bf55c05fa3cd328704d0ce2665a22720d45d38ebe3` | `8d3e028a8145ebb2198b811d2bb37c30d4609548d1ac9619ab2f6d9905d6e138` |
| `SmartPipe.Extensions.Http` | `67a27479d11cadd253765398ce1b428b60dd0715e12eecd385c97a47f42ad6c8` | `2f7ccae2de1f449e2a7fce2dc64e135ca679e79fb3841354fb24df6c24a12e35` |
| `SmartPipe.Testing` | `fc67c8a42b936824d6fcca60ccf3384d5790f8f33411e99a2a40b9646b8a0d3d` | `6bce92bd747a0cdc960cba04250260b1d17945a211322e01dbd152bccf5cc5eb` |
| `SmartPipe.Extensions.Http.Json` | `d87f31892386e52f5f40445338b369e6f45a8a20980960fa917bea0eb7d1c4db` | `ce3dcfcd7e2c166223531ae61fdadc5bb4f09d987e15a53c91b3f6f843852277` |
| `SmartPipe.Extensions.DependencyInjection` | `9b144445429617a0de1ce0c31fe8fa45a3a76f030bbd8721aabdf97248158a96` | `e3666ced16707fda230821f5f34e9860ea0511b6e8565811db4e35259628bbae` |
| `SmartPipe.Extensions.OpenTelemetry` | `67d892d61de547f47a410f3789c1d08fcaef064041d7828a2b06f317b5242879` | `283e49b8c4e2a394e1d27acf166b6677a0a3d3bedd3b07e73ab11d032cacc01c` |
| `SmartPipe.Extensions.Hosting` | `0966012d7cad08adc11d5ef358a8f13291b1fa948fbf9d8d08d3e0bd9d3c9507` | `d2b32a5339512afd88abd5fbf47fc10e85a08797d4a08e661f7cf3faa693f5f2` |
| `SmartPipe.Extensions.HealthChecks` | `3f80eee3bb323369a1a5dcbc79ee2ea6aa38199ce48d1d2a2b81fd7fc0b30170` | `2a29bacb9cba1d2abcea78fb94783c4d13df9abbb40f43f895d56065990ad626` |
| `SmartPipe.Extensions.DataAnnotations` | `94aa9a5229b4b2f044a9ccd5e230daa33bd9e5cae137a1bf08e85f61e0fe92d4` | `c42a06cd815e369ad3d4b66cc0465f1e688d255825735203e8b36f70d9b61e5b` |
| `SmartPipe.Extensions` | `98a0c220736579f897e602d86258bde2869e35d9bb07123c41a07bfa0b763cf4` | `f7be60b447f926be9c812999b26b59f19c9124dc78e58700cbd9c9fc392a6b7c` |
| `SmartPipe.Extensions.PostgreSql` | `69c4020d899110cae8cc9347564735b6711bf8d9ed260b3a26ca78f7245e4b9c` | `e736e009ecb8e30edff39b1245cc66a487f88981d33935593161bf2d2c852c73` |
