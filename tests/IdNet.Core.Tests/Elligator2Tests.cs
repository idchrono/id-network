// Elligator2 direct-map and inverse-map test vectors ported from Monocypher.
//
// Source:  https://github.com/LoupVaillant/Monocypher
// Commit:  f5f0a19a5dc6c14a49adb3cd63ea79a60f6ba77b
// Files:   direct map: tests/gen/vectors/elligator_dir (checked in) and the output of
//          tests/gen/elligator-direct.py (generated, deterministic: seed 12345). Upstream's
//          makefile concatenates both into elligator_dir.all.vec, which test.c feeds to
//          crypto_elligator_map; the same 92 (representative, u) pairs are used here.
//          Inverse map: tests/gen/vectors/elligator_inv (checked in) and the output of
//          tests/gen/elligator-inverse.py (generated with elligator.py and
//          elligator_scalarmult.py, deterministic: seed 12345), concatenated by the makefile
//          into elligator_inv.all.vec, which test.c feeds to crypto_elligator_rev; the same 77
//          (u, tweak, status, representative) vectors are used here.
//          Dirty keys: Monocypher ships no vectors for crypto_x25519_dirty_fast/_small or
//          crypto_elligator_key_pair (test.c only checks properties with random inputs: dirty_small
//          == dirty_fast, clean when the 3 lsb are cleared, DH-compatible, key-pair round trip).
//          The 36 DirtyKeyVectors were generated with upstream's tests/gen/elligator_scalarmult.py
//          scalarmult(scalar, scalar % 8) — the reference of dirty_fast, which itself asserts
//          that five independent Edwards/Montgomery computations agree — by a local driver
//          (random.seed(12345); 32 scalars randrange(0, 2^253) * 8 + i % 8, then 4 edge cases).
// Licence: BSD-2-Clause OR CC0-1.0 (dual licence, verified in Monocypher's LICENCE.md at the
//          commit above; SPDX header of elligator-direct.py and elligator-inverse.py:
//          "BSD-2-Clause OR CC0-1.0").
//          Copyright (c) 2017-2023 Loup Vaillant, Michael Savage, Fabio Scotoni.
using System.Numerics;
using System.Security.Cryptography;
using Xunit;
using IdNet.Core.Crypto;

namespace IdNet.Tests;

public class Elligator2Tests(ITestOutputHelper output)
{
    /// <summary>(representative, u) pairs, both 32-byte little-endian hex, in upstream order.</summary>
    public static TheoryData<string, string> DirectMapVectors => new()
    {
        // tests/gen/elligator-direct.py output (54 vectors: representative 0 with each top-2-bit pattern, then 50 seeded random ones)
        { "0000000000000000000000000000000000000000000000000000000000000000", "0000000000000000000000000000000000000000000000000000000000000000" },
        { "0000000000000000000000000000000000000000000000000000000000000040", "0000000000000000000000000000000000000000000000000000000000000000" },
        { "0000000000000000000000000000000000000000000000000000000000000080", "0000000000000000000000000000000000000000000000000000000000000000" },
        { "00000000000000000000000000000000000000000000000000000000000000c0", "0000000000000000000000000000000000000000000000000000000000000000" },
        { "8799a76a3a4391bb45729a026cf8f6d1cdbb40d3e77887cd42a9734c2e96ba36", "edd14f623c23419700a7cd74f2dc76239fa47660211965965a99aa77c7da313f" },
        { "673a505e107189ee54ca93310ac42e4545e9e59050aaac6f8b5f64292e47e057", "fe565f4fb81417f1d3b31e6940b34e40ca0ffad817d042e634316babd8027104" },
        { "54f4cf1fb1e3c9df4be9d46e5ccbd6422460e48f0e2591a089c7a12c833a27a7", "d8a8c07a6a6dc17b840edd30fdebb2191018897a5d0b7f9e74894ce767bc200d" },
        { "b9e59f8da4b7d22f21d1da5a7a4df7bccfbb43f5e4589dbbd20c5f17bb9afce1", "ceace388a662a6cd143ff4bef872cf1de4cd078aba3069fad306e3a450353769" },
        { "922688fa428d42bc1fa8806998fbc5959ae801817e85a42a45e8ec25d06b2a0d", "dcfe2196fe91db21d115dabf3d7be9f1c2a9ab32328dfacac42e6ea68226ec50" },
        { "0d3b0eb88b74ed13d5f6a130e03c4ad607817057dc227152827c0506529c5d5d", "3df9a743d1b661e888897d0d4fe004dafe92ed4195ef5b3a1ce9e1978b518529" },
        { "01a3ea5658f4e00622eeacf724e0bd82068992fae66ed2b04a8599be0b33979a", "a5c6efa57e71e1e1b8e5c2793a59be999c12c258ae773282d1218d6a1d578024" },
        { "d066e2007d57b5016878b3f0fc59f5a99e95eaded041ef293f6655c5818220e5", "b495adade1ed95592fd72b7eeebc1c52b06cf19de3837ddd81b89d4bf5895607" },
        { "d5abca2d4ffa5c49c0ce7819b5e10ca7dacc1e6a72cf1b1b8b84b2e2e6449c2b", "651d193e2f911e431e0c9156407a52001d9e03d1e2ffcbda300c3780b138df20" },
        { "3472fd93d5db802eeca690bce8270060760e8d3b41b9cdf5a17d0a8623d62466", "1de0956c0e0bb688fe7dbf220cbfe08204e34099f9f51008d94de1470aa03b0c" },
        { "69599ab5a829c3e9515128d368da7354a8b69fcee4e34d0a668b783b36d7aa87", "40af8820c886e5fcff5ae60aaa5cbeacc4ffae61ba3265559da2721c8747c27c" },
        { "ad6089dfd233cd7f2eb5643784a0b8bcb64449cda16d8cc1f0111a8eac86dcea", "2e733ba8f667f0383b2950ccce93b618cd7fec03b35ab9df52649b108a8dc313" },
        { "9172922f96d2fa41ea0daf961857056f1656ab8406db80eaeae76af547c64f08", "bc2b93f9619092f0c1f933860c19a2f873aa33fb8049784142ce8e21cf1a483d" },
        { "6850a20ac5b6d2fa7af7042ad5be234d3311b9fb303753dd2b610bd5334c9940", "936d36852f40bb605e442547445d0c3b34ac841210f1fb2caf76f4afeb82920d" },
        { "84417826c0e80af7cb25a73af1ba87594ff7048a26248b5757e52f281270b498", "6a773c89e490fb86a191874ba177582e4d0f18853af36a8fe8df05e8699ed457" },
        { "b0fbe152849f49034d2fa00ccc7b960fad7b30b6c4f9f2713eb01c1438a3d6d8", "7d42e93da9aacc3294407b04dd077b6e0fadcdd50b757cf9eb76a6842f522341" },
        { "46629efe835990cc0177aaebc8b7f22d72b0f0c9565fff027a64bcc511e4962d", "3088d8580d36cd4efe2ecd269d6540d06266d3a5809beda99bdcc0d01a124102" },
        { "dd03255ef33921370eb0bfad82bb3483c4dae1c2faf11a1f0827147b1060cc67", "8eeeaaeb4f4c61100694cbcd98231bee340d78de7ea8186232e4aa8b16d59971" },
        { "111bc00f4e8f8903225948a02d00e67dc70f65536dffa0c516cc2e9c7bf6d3bd", "72a0267aad88015c637cb5021e4f3447a24af9c4d8d9c088749266671e60dd48" },
        { "f569bb6b6ac92fecbd0ed9f37055c08c7eb49b3325eb415d4cc5d3c4a5136cea", "b8e2cc380e663ee67b0973bf3d2ba4f008ae3757d9584705a30a223e7c1a7479" },
        { "2af3d4b274cb8f1eafe97a8e78155026b0e97d14844fb17e67463a2a0acd1e39", "0b02bd9d9ee2740e3252c37f0ce4da87428ebe83802f506507f7cefe2749a335" },
        { "a0ca9ff75afae65598630b3b93560834c7f4dd29a557aa29c7becd49d7f79b49", "73cb7b97ae5481b764d27a2ca40fc4f98c8e7befd00e0fd354933d7b78af1407" },
        { "2cbb808975483117386105858fb91ab2805ada0090bf8325c4bad000f27f17aa", "a341ad61c17e1ea979af6062730c8ad6bfb9d58cb0e0e078a0c530f477a2c001" },
        { "9a36fe7e7be7cce2b39f522fe2ced3d5bc2c859b771c0eefb61268cca66a70f6", "7b84cb9465f17cf6482fcc42108aa246378a5d2ef72d0ddaf52ae5cecc300239" },
        { "94268b1888c4a743c5a25281a68701c01fabf8676002ed1079255bca6bda1730", "31ee6dcd4923a3d32cd08fe418c4e0f904c173fad73b2fb9ce1ecca599c3ee34" },
        { "1d4e6df41544fb75740bae6a1b76932e1ccc463e0a4d3feb7da1e3e0adeacb4b", "3fd37b5ea7e3e1d503217f61e117030bdd4792df215cf75286f6c0f1b34d7606" },
        { "808afb062244775fe768995402c10b2dcffb0f65b8ba872dc659902dd4ce95a4", "2b0e8c0f5e19ba5335efad0d0c80a9666f655916a45b7a9f97a9a81fa8bfe016" },
        { "413610ae1d5dcfd20319ad845b45b1e4d291ba3f1160cef57bccca69305cd8e0", "e6f378ded9676102e6dab1aee1921c1aed7b23c179916087603168f5d43e1364" },
        { "a4431fb15268e36ac5d7305344dbc11edf2d5511d01acca41887e3751491962f", "a2be7045e755e6507091282caaf362d9f8433616381d7eabd0900d8f45499349" },
        { "f6beef31bb08cea090560e9f24733c921b06af336543c8bf370c91222e49fb61", "5173bdeefec2e7eb3ff1bb0c00ee0385f3064ebb6aaa19d9f85b918f4a94a10d" },
        { "e7a2dae487a2b53b14c28d542f895f913184d44a9da61720b856cb897c39a9a0", "bda53d79c575bc6afa700bdfbab0698777278042eb5acee714265d10d5435f28" },
        { "727b81b1455f79c59077c6abeb4b38e4b98b63cce8e5270f1b2d8b42bccdbdf1", "b97c0cc423a397b9d6882a194b52a745d278e868c8405d02197dfb2cc0622300" },
        { "83be476de634460b5c802c5d2c509acc039a45845bdd30890db2f492225ee206", "a8d2ec38f6552fdc1e90620e3ab8da630c3765a28dd1231252a4642d5f639105" },
        { "e00819a1d38142c2db6e65115dfafa279919085fc1165ee1c87164b5feaea068", "5169b4213b26219559c56542a3a6c706cd0fb928aa021dee72930ace57597b24" },
        { "97350b0977d06146bd7609bfadc8af713d3c97af2929625e44ccdb663c0eaa93", "ecf894737ce77688ad7e4c692e87f99888803868cb223f7c300659a5ed7d6600" },
        { "4de3fc72e672419c49d5ab43c350d54f1b85babc2efe147ebed9fb7a442b39c3", "edfb622de8fe9dcaff6030d7e0259f3b4b1fc7902bdaa9729bddf501a2996232" },
        { "ae86df433f1a10722ea8830701033a389b9a5658aa7cd5222b22c6eb9a572100", "d84b90bb2f90a451065dd55c3047953a5e5f55b5a345d658cc12fd6bedddb06f" },
        { "36d517adeb3e37f8bf7b27a04518f9cd8ed112ef70e2481592bad507f49e1b47", "e8d9fb92fde249aa7bcbab595961555538b6807dddd8481f059d66658490f232" },
        { "65953a9ab4c544df848a1d305222eadcc2239e65cd3d937d9ec38c2ea0a87291", "8e9d5e81f2a775182844ebfc5d43f45f8215b53f2a36ff944d93ad25e26e507f" },
        { "d6916059a6c1633568bcc0e6778ad64ce74eb3b940dab7502492a6d8208dd9d8", "4157d17939398f3d9e3c90cb545feecaea27aebf3b9b4b1a87c2beb6c0555329" },
        { "9de65213b5fee99d5f12044d5ad34f5e5cc0bec810306fdd80035b0a1c1fd51a", "c179f0be6799df2a73ca03217f514a28ff6cdde15a34566a310db38f0b39d319" },
        { "2ba79130ca3e18293e91f414da769124875d4bd16596774ec07b743b49204d55", "473d3dfda8d6b6b5e248cad8c17132de2815eaa60affc1826f5ec7c86a5f860b" },
        { "ea629e6c5c876e330b138c039cfc5f26b140191d700da3f3524295834f860482", "430b59eb26181ffd88522c5d556fafa013b7cb74d5ff1242f0d9d4881c8a576a" },
        { "f85393caffdd45ff11884d57a11d636497d2c051bfddd1dd2daa720a1d6872cf", "8c58836865af924231179a95a00f172959d696bd45f25f6ef0ee3a05adddf325" },
        { "e86f80190833117c5c120526e4641194cd4fcd34bef15742b89ce19127231222", "ef032d013ac8fc071ffe5f991477b74b1c362466b61c55e6ff2247e481a5c048" },
        { "a170e05be3fb8b289b524cfa730bc2bd3a6ebb487036bb097e2235dbd3dac577", "98b20827f7a5974b1a00d0e2521f061c6093e3137f7bf7be75cca7a2a4d56144" },
        { "4c847e17c1720f18a91a1187416f13357d59aa8cf1481381688d44a8e66386bd", "30c6ba622596392c30119585f61a06e041a5aa9791c29d1409ec6b4ed11cd41c" },
        { "82b0fe68955a10fb66272486540ee50312b81ec7d71a1e853761cf261f02a9e5", "37461e96af036b3eb58bff9b34662aad60eaf1069375a58020d04f59d1612d7b" },
        { "1036188858ad4a53b9808c969e6234c3d44c1dc88a5e66e609fae8296d43471d", "1f64716a484aab7e9097be92f7b244b5483cff2a86fcf83a456887d0fa86be15" },
        { "b254226a148d8a70492c4a06db182b5f75459da97b930007882e37de3f1adc58", "30410a7a56b9d26e8d581d5d4652df4c10c367ee28937594a0ad00fa9429cb69" },
        // tests/gen/vectors/elligator_dir (38 checked-in vectors)
        { "d3c41ec20dbe9fc33ccc14823d898066f433a892994ffbcc921e9f5ace519d02", "170a436471aaa00d817436197fde47fa3320aa040b48d1d2a9f155e15ce3975e" },
        { "e03a05ebde6ca000cdc5c539bf48a1d08222483b87693046e00a411a8d93dd34", "b8e22e654ae391c44be4760a30d13950651d454c7ec71f0bdf7c5669bb22b564" },
        { "ec3afb86e23aff9a05c54b4274abb5daf77ad956b5a4a38caf7529866e5f5a3e", "c1f0588b07c7624ff31b1465354d7a55eee0ce4302f4d91fa88236cfd808501f" },
        { "4bdb87edb62cc3b3bf55ff767ac7e3c801c7954d2b5c03d3a26811dd6a8ad929", "9208e81f3ae66b2cae22b4e0f25ca380ad211a5d44284dc1b741401f0decf964" },
        { "b41d9ff0d16193a77fb6d68f5fe9d2dc3f8c722a4511ec3e95a184db3aebe617", "e5bd8597bf26ef88a9e759495fa74288822ffc2ab77dc344d7641b8fb543fc56" },
        { "9a8871e5d563da6919f1f24a91c2cad92ed02412ab1aa8b321d1a84459bb8e2a", "68df2c7c319d39ea9c0fa1e53da178cb5668989f2657f6d25bdda489da83ea16" },
        { "82a4c02a4d8041d5f8899c126bd3889fcff3d5cd63ee8e70bbd64b585fade926", "bb963159d8ecc37772b0cf00d9ca0ed37a76d9b306a6f8f64ebefc8f861d5f5b" },
        { "02712da5a7ed5c4ad4117eff95b84cad5b76e67f7dfbcab69215295a7aac4228", "d7c1d9ee82b24eac542594a44c6f6653c9a8e19918d612f27f99351b30b8d864" },
        { "140b05608cf89a4c4cb822f59ba8b25b300e9a36108d21e5c26a03240b5b2a31", "058070e8efd599be224ba79dc4ee86823c41c14d89e651a7cd968293753f151a" },
        { "ab98be98602474dedc91d15346bcb65bb833dd75518871f70bd26e5bfe712931", "215524de571c221e08edb912dbe9d9c386d971e4239835ad155de6fa1ff82f28" },
        { "538155639021f156812c473ed3abff75063fc4bc5e1e78ecf7f1f7fed8594a33", "d47e10faef70170b6a3ba0ae4727ba6cb86f16f29a7e7747084310a0f466933f" },
        { "d261f7d0d6ce68b6d698c4c61d54ec301dfc94e99b5f47df34a3def8e6568233", "ce674898f882e57c6cdb41a58171cd75233a082def385ef326e35e99e1c1102d" },
        { "6cbb36ab7acb90459bd526f6177bc20c49cdcecb156a14a1f65924c7c219211f", "119a846d3fd2387621eb3e22bfa95eb7ee3abfda1cf5466ba9401ba08de0152b" },
        { "664498366a736b04bc592cf18b8ac7bf94b7fcb985d4b77252844e2eeeb4811f", "64a92a41815b38eb01e4f6e9aee7e34fa2f8d221e9da0502af542c3c203d262a" },
        { "11bef745f0f627555fa65787043ea5231e057fc3bb2afc1903b13f88b494cb00", "94ce42fb8d978dae1d353ad166b2b5ed24b6967bc0ea90f792f49b841952b844" },
        { "dbe6aa62ba71ccef606f3cea913ee21b1c98f46c1a9b4ee33c843cba7cea4127", "2a3bf5765ba945c5c7df871cecfc7374e0b655260f5eb0553e5901442cfca879" },
        { "a8b34d537d591177ed521aaacb4d0917eb6d49b60353d9044d4c6d5fc09fb20d", "d9fb40edd0f4532024fbdfd74fefe50739820085d0d9f6d9c5e9e9523a05b37d" },
        { "c5cc85bd95d812d739c704e80c03416f75ae5f6ff01c929548feee5e599cd907", "a9b74c3c12e4efb31a1d26c7677773bf223d8cb120bd552a8b6f92eadd35ed48" },
        { "949523d0fa2e180612d9a776c655d08e0b16d37dff8457218e3d31eba4531413", "1bc05bdc88c88eba38270af970abff204cfa8b07bd7fa78ea4ab5c04d1ab317c" },
        { "2430a2b8a95d2f415f2f2a2a9257ff03a305ad9f2ecdd84ba0aa6760e4b1bf1d", "7e73a15142ab131d176716129e69161b33c34ca2464b79703f47ba4cf0dcf92d" },
        { "ec76eba0794f9a6215194d5c1bbd6b17502ec6b80d9af029d36c30a705e2291a", "5563bf02a1878455a049ea1bc3c608f69f215aaac8a678977626daa451e14112" },
        { "f9ce1ac470f31bbf3010c779b0a8419634052b28bd8e9ad1f07547d70f609313", "bacf5302a799ac7f459139f6379efa3083457679dd3d2de7431aa1c7d958c725" },
        { "e87526cc0db1adad5d496e25949461c13bc0573e4cccf2e76c2eb535ce40223e", "b1acbbf9410113a467ae0d3731894cc67a131208af70e2f16758a4be0bb6706c" },
        { "7a48adebb692fdb8e5a2176389f3f0bcbdc1956b0d57acac4a8eda87b577e618", "22997bed0e3c6023e73fb371e6d3c5c3661a87c6f3f787ba6054e699aef5aa64" },
        { "e73507d38bae63992b3f57aac48c0abc14509589288457995a2b4ca3490aa207", "1e8afffed6bf53fe271ad572473262ded8faec68e5e67ef45ebb82eeba52604f" },
        { "95a16019041dbefed9832048ede11928d90365f24a38aa7aef1b97e23954101b", "794f05ba3e3a72958022468c88981e0be5782be1e1145ce2c3c6fde16ded5363" },
        { "f6ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff3f", "9cdb525555555555555555555555555555555555555555555555555555555555" },
        { "f7ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff3f", "9cdb525555555555555555555555555555555555555555555555555555555555" },
        { "e4e4c4054fe35a75d9c0f679ad8770d8227e68e4c1e68ce67ee88e6be251a207", "2fd05944d079627cac0b3c292f72d41b1902b31c48457f42ab35dd10fc4eb013" },
        { "48b3753cff3a6d990163e6b60da1e4e5d6a2df78c16c96a52d4fb01ea4ecf70e", "803e8e870b922ae41883e7b41b534ea191c1eca3f657336ab652b7c683ac0176" },
        { "81ac001b08d6577bd91ce991c4c45c46bc84d5465fc9139bf17042ae7313181f", "eb0f19204beb1f397a0e8b8aeaf70fba944f4707a86d0edf4bf58cb289d6110e" },
        { "7afb217bd1eceeac1e133aaa9edb441fa88ea3ae0eaa06cb9911b6d218570f12", "5e5e130e90024e8378c8f61c7033462c1f2bead4bbfc05d1bbd592d34c620759" },
        { "4a70a7e992b43e0b18578e892e954c40a51abdb5a85d300c32f391c45d6ef41b", "dbd60ec2c1c945a5c53017a0c74e38625514307da10a65aa2523e8d3eba2cb35" },
        { "043ddcf4214f24ea6ef6b181071f299aa254a4606ab6a058e0c6fb5598218d37", "6a2ec7cf38c7b8c76a3e40e5ec25ea7b0f82215b27b31bf3fa2bebfe585ee44b" },
        { "1deb473f7d04c152e7e857736715dc7b788aca39a3c96a878019e8999c815c17", "94d5d8b30212b061affa45fa95a27dd48ad053c9e80d3a066b821affdcbf6970" },
        { "23dbfbde05e6c71f118afc0dedb5b9f8dea398b2d764bca68dfc023a9821931d", "468c7bdac19ed43aa625677d8416337c2b4f48b950755b2b5e7d664b3b3f4d03" },
        { "389e38a072cf1b413bb1517c3fe83abebb1cdf3a218abb1b0c01da64c24f592e", "6d15f8b3b5acf7be2fe9408fd1930f20c56da37f150485ef0e6243d406eb3f60" },
        { "d19cfb8cb3940aba546f0be57895e2cc869fe55aab069c5abcf9e7ba6444a806", "12524580b61c9f88f4f1cd24042002b0df4bc3feb242555bf276f96453c15826" },
    };

    /// <summary>(u, tweak, has representative, representative) in upstream order; u and the
    /// representative are 32-byte little-endian hex. Failures carry an empty representative
    /// (upstream's dummy value): only the status is checked for them, as in test.c.</summary>
    public static TheoryData<string, byte, bool, string> InverseMapVectors => new()
    {
        // tests/gen/elligator-inverse.py output (74 vectors: u = 0 with tweaks 00 and 01, one failure per cofactor, then one success per cofactor x sign x top-2-bit pattern)
        { "0000000000000000000000000000000000000000000000000000000000000000", 0x00, true, "0000000000000000000000000000000000000000000000000000000000000000" },
        { "0000000000000000000000000000000000000000000000000000000000000000", 0x01, true, "0000000000000000000000000000000000000000000000000000000000000000" },
        { "2920d46f2f37b04d00ff73df4115fda3876810c2144e94a7e6d0c09290ff7359", 0xd5, false, "" },
        { "70e7a067416c79ca10ea92e00b0e15cd50569e3298b6358ad6b016826b1a5b2b", 0xdd, false, "" },
        { "89bbc72dc9f7f5b863489c606514a39f4e844061ba5c9dec8095fa8c8e657170", 0x2e, false, "" },
        { "8b12bcec65c17f6ed5d42dd5098b121d118148190d62adb51b438e56baabd951", 0x69, false, "" },
        { "af46ad503ebf711a76c8a895c9d1d919289420f1e11c9b79224fd53e42b17d74", 0xad, false, "" },
        { "b51b86597d5856e07a9647c6f67d84fefb846c790c2c61d537ca150b26b0b431", 0x92, false, "" },
        { "e50e3434457650b066a9cd7bb729b55f595fa5d6d0bd6dda0c482c0c89476c20", 0x76, false, "" },
        { "69638b8f1aa12958380ba71393257725a59f047f96dbcea4eca7b2be3e9e741a", 0x31, false, "" },
        { "1427a363a2286c54580aab236b5d7cf47d602e0d9c0d94bba8f680616842c75a", 0x18, true, "fc2b38c87df2a362e566b7cc761175eb68b9dbb56e82e6a6c2f47f4c38a3df0b" },
        { "d5dd92436f485df55fa5ee37ea52efbbe2c297e4a7d9fba4bc278941bcd22700", 0x50, true, "1ec4e82112b4115cc1c7fcbfba6d0494c256b0fe5fa0b3e5c9bc085e0377b64f" },
        { "e8bea44b60edffe33af78b468a012b38d5c80e0f8dcc5c59bdfcc170d0e9f712", 0x82, true, "fdfed379a6ac45eee2118241beef90dbc076849d3a3f9e77e79f880ce4a770a7" },
        { "17fe32cdcb47a24c922bf550b1ba1831bb74a982fa4c11674e2188c05c245a5d", 0xf4, true, "94db6cf4f593eb7458e3b50a20a6eecd8ad13dba207248a122f9834a74c76ee9" },
        { "056988ebff4a4e0abf23fbdc7bd9eb7255a294dea35e3798a6da8ea187a7350a", 0x2b, true, "80e7dcd35bc8f1c1ef26ee0ed6371dd2fe4b62b0e09667a52bbea767ace14517" },
        { "8a97acb2416893b4f3addc63239943ade9735dfd0ed3d2d3ef66b860ee59fe32", 0x5b, true, "2dfa97a41394f7f2551f1d85a30160def878e088a7a5fd888c5e9ccd3a531f76" },
        { "06c7a27652309b1cf3481a0e8312b67f8e357dc4119b39a03ce8a73e5b39581b", 0x85, true, "91b895b41576bf1bc02cb5af5351d05ab9a0cd0b064a283d618181e47f0e38a5" },
        { "d44a4b29720d14105cdb919f313040ba92c1b8440bd9647078d47f75dda4aa2b", 0xe7, true, "e870a0d7407e871ca8d5bb40e6d27c8c981de494fb9003de199d740aebd4f4cc" },
        { "dc5c2760df5144ec24c017a0dbf0de49bcb4c65bc9311972d05039812c24ae72", 0x0e, true, "4181a3c80fe49efc9ff2bde332545de1b10e8fa121da8aca0c890bce926a4034" },
        { "f3ff20cf76ab2efaea90aefe44b2e027ffe136e299da8761810b7d288990db23", 0x5c, true, "6cf1555d061cd9d2ba993bccc143be15026a6083a070810790f422523beca46a" },
        { "8f1923e131b91cbd52d39a99c710b347816aa08c901fdb3297a90b74e64d754b", 0xba, true, "301309719af2f71f9dec31dd4ac11c6204061cfcbf745ce07251f3fb7bbd029a" },
        { "00d83a7fadc186b71b1e747f48d777290c5c8bbe1befd5d529c611d86a65ae67", 0xd4, true, "91ecb42d0db154906e4dbb08cea03614b71a88531a7706dfdb40603c19b318fd" },
        { "98bfbf9b5aed19aae606e9c59b168c1c637333cbf1ca924165ee562753d5177c", 0x1d, true, "81bb15a6c136b4eee1e2e03821c5670d3f26fee6087052a3cae7e9092e60151b" },
        { "b8480e2b0c693b0481b28da0944573760a46b5549008a3608da1382fbd4e5869", 0x6b, true, "86bcaf8fecd79b7375f2403798a961d2c0965e0a699d10827ef3562b9a964165" },
        { "e67ddbdb7bd4c67ebda44d6e0e9dc2e15b5de7c992c3dbfbdc0971e97523ff64", 0xb7, true, "52a2b0815ab713330013e44766e6b50b4e48d9123a9c855023ff42e3b4072cb3" },
        { "fb1d3c9c011fa18446fa2765c599615e7f3c7d5ec12fab673182009572d9da70", 0xef, true, "b78e92dcee8b15210e0abbc2f2f94fc3bada7b804e05c9752fd81ab22a7469f7" },
        { "817ed242179e5a7b8080b0e2e380eb5d4c3cc96a3ec81a38b925c6b162a34151", 0x26, true, "f8664a50630d48c3bc67cbab3683827a0d8b20b1336bac6a07ccf359cffbf925" },
        { "a164026a9403c0f4a5ca845391f8bba46c27836b0503da38b0b713cefb665b5c", 0x78, true, "ebe6225a1b8d47b1b18c1aaf986bf6bab31dacf03e8cf8c64015ba785f236368" },
        { "c0c9e1814bfd6b81c4bce980a33f01f666d5d4008a2134e2325f0c75582b4069", 0x86, true, "0039bdadb10b393f4358d66b231c55401fc65f053090f74929e62a6352f77986" },
        { "849c086a64aef9e5c900b4ea40fa3634bc0d9b882ca9e4d45af214c6f8a0e61b", 0xf4, true, "00f29e9545cd7eadc6806092794a16e3f6943ed42b74393f65099085266899c4" },
        { "f7dee61edaa8a1b2d10157013005d5ad35c03bc3b96a5d81a448d6986244fe12", 0x09, true, "b797cc651188631e07d8674bd977414dd8014cf5799a6bb8b6abbb3a44a23b08" },
        { "a65d9be651432e20f63dd4f6b4e8a512943dd9e184885afffccb129857ea6479", 0x4d, true, "82b4d9f9076a927cffdf69086bed03c8895e9ffc6514079d53da9a48b7054c6c" },
        { "38f2f3ec892e4064a493d8020e11954a6a6115624c44713af3d19d4264f5591f", 0x8f, true, "f6078e99267df6f0a9df48babc23fd51c09ebfb64789f37ed790218ac4240297" },
        { "f2e1a5c6fa6be5e4c3d6ed5d50ebf9cfd403e9710aad0a48a8aaa9ed9d31ec71", 0xe5, true, "af4a8a54bd138b0716b3ba66089b6f86e9f19158f65f9e10046850294787a6e4" },
        { "1d6b2957737a440a13bf9de9fe6b8d2708eb0d1ca3b35768f03cbccbb8adc228", 0x34, true, "6c19f0c1ac8776fc49a448788d9a16e9404cb27c9088d8e73339e90ce1ec4d33" },
        { "db9f2ec277b45e99e1a1e1d47528c7fdd32e3eb422f8cddd50069805eb68e535", 0x78, true, "0a962dcb693d942db8e11ae9a1268b55813294aa5fa599f90228337278c10e58" },
        { "e6608e3f4753e17028e0e7ae79f55eeacf3b4436601689346217577ac69be141", 0x82, true, "f8a72649ec6204b70ebbfceeaf871a6615ee272e3f7279aef9b1b1fcb926d6a8" },
        { "001c5965388997117e91d105f95eafed1650ffe5cce62d2d70575c0e0623ea46", 0xee, true, "4d8047283a0f75236a099463dbd2ca3e10769f6586342a036825e940940296c5" },
        { "be42744cb5e3a2a714a2bb219ab6d09ac0ee43bd9e635b5dee80b84df4ac0148", 0x11, true, "9a891a6da69d1fcc4a9bc44e345d1097fa6d13cc70a73c0d4d0898bc71e5522d" },
        { "a257b622f2c2fb09b8713649959cb91c045c9cacf9f0cb11488a23994ad50206", 0x69, true, "c375f5866398e6870ba9604de2dcb5d095fe9e7295aee9d7d537cbbbcec82a4b" },
        { "5a58f620a2c9be7e29c234fe891dd382efa0a49ff60eccee108ecaea3b14355c", 0x8b, true, "f427ca009d0f3f6bc0ac0b3e7505dfb782f68c63f38b80eaae27f153fe789593" },
        { "affac05f504c48083b0e730978cb44cb8a6445ffdfd623017be1fff7a15ee05f", 0xe7, true, "efc2ef837021889de806693c6f63ca6789906e5dc802d4eeea603c889ba1c2c5" },
        { "c270fabed2f078943731b6ddc849b5f0125171271ae2ce81d86a1da632776746", 0x0c, true, "002b7d7cfc1b3720daf1e9dd1bc11e518543bed2ee8c2c42ea710f8c301c1518" },
        { "62ea2fa47352752410e228319323cad8f949e451ef25a020bd9142a60ffa4b2f", 0x76, true, "70f8582d7cde43ba6de0d4357866cb2043a678d81434b50b15f50fedbc96716a" },
        { "b37dbe821fe25d9ba2822af13b4d6961a66e8dd232aa00a2f5ee168e2c578b5e", 0x8c, true, "f8fa144d35919e12115dd7984c18285bd11934cb8de5a383f181e87e77acc6b8" },
        { "dd3cdd732875e5b8113889ca4a9fe818391956e05bb005c1bbb7929422931a5f", 0xf6, true, "40ff9ae02c6392bfcdcb8cd5ca5952221c4abffacb69debc12bc463f1a296fdf" },
        { "0008ee699fc783c73a85fbc609a530e35fcc804642d9d3b57b929d7c6a4b4d15", 0x2f, true, "a34d1516618e13e1760af8d46e253752033ddb2483305d12ece7ab0be6c7320b" },
        { "7d646eeebecb6316324778af99a91e3a6905f5875779d1524b94999facad4670", 0x7b, true, "0d030cec471e96ad3a82d2ff81bd6a2b2501ba30a3479cad4589d500bcefe47a" },
        { "072f4f19cf3e518db62b03f5464da24465f8b8f173df60b12853c3843ff05f5a", 0x8b, true, "3159073026d2e26960c329f1e286de7390d88badf89b153b0c8c4ab688e5a0a8" },
        { "3249cd09642c8e1e6ff43dddb9772196e4dfa44dc3243472776c693736165f00", 0xe7, true, "c02c08c9c0ee31b32a1cca8dd0ecab5d94d2c1bcdc5c265aedf34e03cb7cf2d6" },
        { "f7d3e1565993735d2d7fbbb94e7e54e6138fb98c86e30adcb88ff36025f3726e", 0x34, true, "7383dc41065f9f88835b859d33b3437f03c567c470d74b318b68ce0d68b84203" },
        { "b057ab915654066dea1735dc48330cb086f52eca91ecea5087a93f76b5c18d1f", 0x6a, true, "cdd52a99fb7692277f6acb7a3963e75cb11804b8c204a4dfcd70f7d976b8d07f" },
        { "08e42cf639e4c48552c52f123b7f11e0c8258f28bf5c6a6be7d1c101294c2a10", 0xac, true, "d9e4027f5edadd43857b65bc018876320091df89efd58e276899a47b69a2ca97" },
        { "ddaa4bd645b9d655727ff1fa8655ab9c14e53760e01fbfcbd5a45bd6c63db159", 0xd8, true, "b24b3a65dcd9331c1d66cef60a0ea98a086e6e6ef3d3964a27da20f5c04bfdee" },
        { "5252764f6f3bb5dafa8488074200255ca9503b1e1db79e3dc5b5fe29f8a28417", 0x09, true, "a4c89e6bd947101ec4d33309e2adf0db1a7cf8016c4e40a152b25b670822a021" },
        { "f79547a8768a5bb6e1adec21a7e2b5161bea636482a41cc641a5b98a1f5afb2b", 0x71, true, "66a4d2b119852211a54c4544322dbd5f1db237d218da035acbad9f77f4d2324a" },
        { "affcbf0c9dd38ad4d4966be3fd73b2dff294961e5d9b2ea522c105383d084412", 0x81, true, "8a40af4847e06606c63f04c176d55c31a1f41127bfc9544bfda7942170402298" },
        { "535133cc7b8c4633000fb1f5d14a9b10c33589ab9d9bc43319ae78fb28652e75", 0xdb, true, "95c1fa9d1aee1c28ed26c957192e51e61cc6c55611f68f874e4b707da20eb0ce" },
        { "c07f8a850c7e4ab54b72a050936b9d0857601ab83bd2697e38e387922276a952", 0x2e, true, "16c8d0cf0f263a7cd9def325999745de4f33670df798f37251836ebeeb855438" },
        { "01814362c22300e1485819ce233b577cadef158049b5672b094577399946e126", 0x6c, true, "d25fe52c78c27faaf0c701e2e33c440c357237ec4fe579635b6c8c54e824907b" },
        { "be7c9f151c0a2cf08c977ce6588e0335cc4eb0bbd504eefc4f81b3517e7b3700", 0xa6, true, "60461ef72396f814d429d4a5cd7863529e93f74ccfab61c125b1312fd128b293" },
        { "220201b138c86bbd1ed6b4cd0a3de4cc14e6bad26e2f79d7b83229290142254f", 0xca, true, "767aa5e2bf3397832a43ce55b78483f049e46e1fe18e5bf8ccfbccefff90b5e2" },
        { "5be7c4996c671a95d64eeb16b7ba97669e8fbf32148be5ea45f2712adf5e1634", 0x23, true, "d2fc0dfb5e4e435df2bf933e1472d6c8c25fdafe74c6ed8d34ed7f89028d1600" },
        { "5a4217a76efecb756da1a581a0bedf25e162f38257d00774780dab4e8a75363f", 0x51, true, "0e09b5b304815c17a13b86c9c3c6694f982ee7b43a7e345c77787274ecc61b70" },
        { "f6a08a3c773db0907dc0f4c39865264c8e28e12b5724af1d4c6ab31b887cc33d", 0xa1, true, "28b89dacf3f0716a99839c47af15791b142bc6d7c7c8c35f407907b0eb195189" },
        { "6df0696e07487b9bc41fbf6eb39e9af305d037a4b142b857141a0679d7ea9a7a", 0xf3, true, "fc92c474a50bdb4db42c9d4bba02759d31ffddabc5cf77a00471b6fdb4a87ae4" },
        { "f21d26ff005fb41c03889c72aa1b4628b3ac25f8e6b8e4c2f6ab85ac5d172d25", 0x12, true, "8740875896cd4b06145a5d1eae37043f2b05bc954fd3bc369a13fe9942136814" },
        { "a3e1baec82f32a1002f2c6658d18efebd1a8440923344e041563b03812835929", 0x46, true, "4a5222d159c452e0fc57b11bd2437101facc685d169714da689f173391078160" },
        { "b19becd5653cb9959fe3c9afac636cef78e8d4379882fd3bf92456bca9febb2f", 0xb0, true, "8c1f1b4302dab33bf2e45c67c06c0b606c28809fc8b3cec57d69cc14ca48778d" },
        { "cc998515d6c7e8138a58d1ec6be9f5984464086adb1f4f0621c5f18613d03409", 0xe8, true, "f66ed6c33c3979edf9bb25b682782ee05db497345e96f7cb9e4f8196c42418e3" },
        { "eda092e8d163cf97d44764510ccfb4cd0b8f4f67d32d3a202eae0adeebfd3f6c", 0x33, true, "c854ba4f92750d73754f4b04541a477d0998a144c579949156a17c1578754530" },
        { "99ac85797acd80463592dd4199523444a97f1e8a38bda49c9b76e96ae2157720", 0x6d, true, "c52f27a6ee052abaafd776820a0d8fa28ec91bf3e6c3706ce260e4cd7e66c27a" },
        { "a26aacba37bce221764c2c20993d599ac683c7ec3f0f0f6ccc10d469febc461f", 0x85, true, "be6baa39dbfb1fc6c4768aa6a7d1e1aa0126910066d6a7a49044b94b1cf3de8b" },
        { "02fe142043ef7c827b348903d17e5548493706841355c3692a56241332031671", 0xc1, true, "65ba0358ec1ab944a128f4b7c9e800e41e86d2eaefca9b6e505aeb8df96f29fd" },
        // tests/gen/vectors/elligator_inv (3 checked-in vectors)
        { "e6f66fdf6e230c603c5e6e59a254ea1476a13eb9511b9549846781e12e52230a", 0x00, false, "" },
        { "46951964003c940878063ccfd0348af42150ca16d2646f2c5856e8338377d800", 0x00, true, "2820b6b241e0f68a6c4a7fee3d978228ef3ae45533cd410aa91a415331d8612d" },
        { "46951964003c940878063ccfd0348af42150ca16d2646f2c5856e8338377d800", 0x01, true, "3cfb87c46c0b4575ca8175e0ed1c0ae9dae79db78df86997c4847b9f20b27718" },
    };

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(DirectMapVectors))]
    public void Decode_Matches_Monocypher_Vector(string representativeHex, string expectedUHex)
    {
        var u = Elligator2.Decode(Convert.FromHexString(representativeHex));
        Assert.Equal(expectedUHex, Convert.ToHexString(u).ToLowerInvariant());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Decode_Ignores_The_Top_Two_Bits()
    {
        // Mirrors Monocypher test.c "elligator direct (msb)".
        for (int i = 0; i < 20; i++)
        {
            var r = RandomNumberGenerator.GetBytes(32);
            var u = Elligator2.Decode(r);
            for (int top = 0; top < 4; top++)
            {
                var variant = (byte[])r.Clone();
                variant[31] = (byte)((r[31] & 0x3f) | (top << 6));
                Assert.Equal(u, Elligator2.Decode(variant));
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Decode_Is_Total_And_Returns_A_Canonical_Curve_Point()
    {
        for (int i = 0; i < 200; i++)
        {
            var u = Elligator2.Decode(RandomNumberGenerator.GetBytes(32));
            Assert.Equal(32, u.Length);
            var x = new BigInteger(u, isUnsigned: true, isBigEndian: false);
            Assert.True(x < Elligator2.P, "u must be fully reduced");
            // u is on Curve25519 (not its twist): u^3 + A*u^2 + u is a square.
            var rhs = Elligator2.Add(Elligator2.Mul(Elligator2.Sq(x), Elligator2.Add(x, Elligator2.A)), x);
            Assert.True(Elligator2.IsSquare(rhs));
        }
        // All-0xff: every bit set, including the two ignored ones.
        Assert.Equal(32, Elligator2.Decode(Enumerable.Repeat((byte)0xff, 32).ToArray()).Length);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(64)]
    public void Decode_Rejects_Wrong_Length(int length)
    {
        Assert.Throws<ArgumentException>(() => Elligator2.Decode(new byte[length]));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(InverseMapVectors))]
    public void TryEncode_Matches_Monocypher_Vector(string uHex, byte tweak, bool expectedSuccess, string expectedRepresentativeHex)
    {
        var u = Convert.FromHexString(uHex);
        var representative = Enumerable.Repeat((byte)0xaa, 32).ToArray();
        Assert.Equal(expectedSuccess, Elligator2.TryEncode(u, tweak, representative));
        if (expectedSuccess)
        {
            Assert.Equal(expectedRepresentativeHex, Convert.ToHexString(representative).ToLowerInvariant());
            Assert.Equal(u, Elligator2.Decode(representative));
        }
        else
        {
            Assert.Equal(new byte[32], representative);
        }

        // Upstream: "the success of the operation depends only on the point".
        var scratch = new byte[32];
        for (int t = 0; t < 256; t++)
        {
            Assert.Equal(expectedSuccess, Elligator2.TryEncode(u, (byte)t, scratch));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryEncode_Round_Trips_Through_Decode_For_Random_Keys()
    {
        // Property: for random X25519 public keys that have a representative, Decode(r) == u,
        // r carries the tweak's top 2 bits and its low 254 bits are the non-negative root.
        int encoded = 0;
        var representative = new byte[32];
        for (int i = 0; i < 200; i++)
        {
            var u = Crypto.PublicKeyFromPrivate(Crypto.GeneratePrivateKey());
            var tweak = (byte)RandomNumberGenerator.GetInt32(256);
            if (!Elligator2.TryEncode(u, tweak, representative))
            {
                Assert.Equal(new byte[32], representative);
                continue;
            }

            encoded++;
            Assert.Equal(u, Elligator2.Decode(representative));
            Assert.Equal(tweak & 0xc0, representative[31] & 0xc0);
            Assert.False(Elligator2.IsNegative(Elligator2.FromBytesMask2(representative)));
        }
        // About half of all points encode; 200 tries with fewer than 40 hits is ~1e-20 unlikely.
        Assert.True(encoded >= 40, $"only {encoded}/200 random keys encoded");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryEncode_Inverts_Decode_For_Random_Representatives()
    {
        // Every decoded point is encodable, and one of the two signs gives back the original
        // representative (after clearing its padding and taking the non-negative root).
        var rep = new byte[32];
        for (int i = 0; i < 100; i++)
        {
            var r = RandomNumberGenerator.GetBytes(32);
            var u = Elligator2.Decode(r);
            var root = Elligator2.FromBytesMask2(r);
            var expected = Elligator2.ToBytes(Elligator2.IsNegative(root) ? Elligator2.Neg(root) : root);
            expected[31] |= (byte)(r[31] & 0xc0);

            bool found = false;
            for (byte sign = 0; sign < 2; sign++)
            {
                Assert.True(Elligator2.TryEncode(u, (byte)(sign | (r[31] & 0xc0)), rep));
                Assert.Equal(u, Elligator2.Decode(rep));
                found |= rep.AsSpan().SequenceEqual(expected);
            }
            Assert.True(found, "neither sign recovered the original representative");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryEncode_Rejects_U_Equal_To_Minus_A()
    {
        // The paper (and Monocypher's elligator.py) exclude u = -A; Monocypher's C code would
        // return representative 0, which decodes to 0, not -A.
        var minusA = Elligator2.ToBytes(Elligator2.Neg(Elligator2.A));
        var representative = Enumerable.Repeat((byte)0xaa, 32).ToArray();
        Assert.False(Elligator2.TryEncode(minusA, 0xc1, representative));
        Assert.Equal(new byte[32], representative);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(31, 32)]
    [InlineData(33, 32)]
    [InlineData(32, 31)]
    [InlineData(32, 33)]
    [InlineData(0, 0)]
    public void TryEncode_Rejects_Wrong_Length(int uLength, int representativeLength)
    {
        Assert.Throws<ArgumentException>(() => Elligator2.TryEncode(new byte[uLength], 0, new byte[representativeLength]));
    }

    // ---- Dirty keys and hidden key pairs ----

    /// <summary>(raw private key, crypto_x25519_dirty_fast public key), both 32-byte hex.
    /// Generated with Monocypher's tests/gen/elligator_scalarmult.py <c>scalarmult(scalar,
    /// scalar % 8)</c> (it cross-checks five independent dirty scalar multiplications) — see the
    /// file header: Monocypher ships no dirty-key vector file.</summary>
    public static TheoryData<string, string> DirtyKeyVectors => new()
    {
        // 32 seeded random scalars (seed 12345), cofactor k mod 8 = i mod 8
        { "38d381f282884b74a7529e8c512076292a4a2f878452657d5bfc224b713902bf", "a31a0a1cc0d2af26581b4552b5fcbe33c9fb732d3a1487b9b3854f880aac3e1a" },
        { "913441d4176a14e2fd40054cc3dc2faed4440f08f42b24552942672f815e5369", "6b7311ec96c2f3cd14efb3f565b3db8bfa98a57d03ad5c2ec55c132dfbff9058" },
        { "6ad871c05da46b9fa8b60f8501e751b23e0884bbe216899312e42b3090e2ecea", "f690717f6d8c0390db373b2749b8b9b09bb3fd8778e7d89c192402ad99b6a735" },
        { "0b1855b7c2a20737107167bd2701ef15344894d437779386552accf45d98b9d4", "38bf6837670f559b81e23e7f3ddda21f98f3ae15d71bc1ea5976c0d37ac1827e" },
        { "4ccbd2ac454d194e8f8a429946d39ea342b5fd74261f6f52305bc4dbb1b9563d", "7efe3a03399ad73794b7c5993fc0b5cbe694d3c1ab577e5440a1c2d3d3503e36" },
        { "8d94937cb194d60f526f78b5c4b82a78b3b05a2534d80654573f57ab3f327e42", "d83e1899231febf4b26d0b2879afd01dc23389bc8e43d536f54162a0e952930f" },
        { "4683125528b695d6d7bb2750a9f61d699a89c8dd87b999ea5e095ba89e61ca04", "1c9884417399c4a7f65c0da42953de3a674e79f366fbba1403572da0a897a54e" },
        { "270cc233014657b85f2e39d589d73dcc7aba2750342159bcba2a7f419180a3c5", "570e2bd5c67f6f19b6da8490597715807eebfe7bc46bcd696798de26514c670e" },
        { "80dd0f9722fc4c1a687a016560deb37c68dd83b125ce978ff381e5a0c019b5c6", "7f8a266658e25b7641fd7abf53583df9e109745b5e92c865df92298a8ba98b3a" },
        { "0155febcd7d237afc21c5bd899b442a039a6ef4e29bd524d39f66d4ebabedf4c", "c8b4af9635f9ae35011670be3ea358f943915d4ff0e15fec567e41db98650d30" },
        { "ea706aa3af20daafa35b7055dbb09b74e16036f25168fa59ef0b1d076f555f5e", "845939a23a65cda9d0165e368b8422a6fa74eb2a3d901d85eaed8676c42f772b" },
        { "1bf43d6a33a7315ae00264e96281d2641ed02c22dcea86496c90a59714f11237", "48fbbe74847d9abbf095f8e1cdcaed727dd5292abe136822c19258dcf25a204b" },
        { "bcac5948b8830e33eab54bf86d457e8debe1b97c4d4911f32262de36e371509d", "53397fa03a2a5b39e226c8414a397ddb79b21bff458169d47820800af73ce648" },
        { "6d1ae79733970be24caa5e1d1a86aa7eda28d4e575f1a7f0f3cdded7235ac919", "58f00cedfd0cc6d803212c2e9f10b190e890d358b8041bd82a5fbb0468cec87b" },
        { "7635fc1efad1809073411d3c0818d0c1d9d4b4c252e5ab165911315ed7bc0a01", "e10ba04a26ffd98c2ea68523485cb3f587613cd477abca8a20cdf5ad2b63af75" },
        { "b7a9be685df7b9c1ffdd3b012dc2c86f768c9678871347aa90d4ad3ea0f7dc38", "233b7ec649388dbabab10bdbd146b8e13a3a29907ccf491ad1ee3c1742594475" },
        { "28abd4d1a42d26fa2654ec80911251e7161ef12c6bee99ecf31c66740145958b", "9fbf26fcb29f4831cf710bf01be3c37b691617645c20e89970678cef4566cf53" },
        { "b18e04cb320d1eab41e30536bf53b4663a779acd05d2be85229134c50669ccc6", "e2f7431c30dd2af02917d847d52e796b6867b631732de984a9e2640c26fe432d" },
        { "ea34979aa8f54feffc922068d29a7ef2e202f645868079eb061cd852e0f8a8d6", "7868898eae341f8a1d2aa5fd6d16a6ad0a87f2b3f5816c2a1d995aec84335666" },
        { "5b398d8451f6c148f189a4a7d0b68b2439ec5a8a2eb3bc7302dea3db490269aa", "45e8cca5f61d609e1ef700e493aea76a7e8eddbae111b1fb0403d7fe5e8c7538" },
        { "5417f364e33a749b5998601ce0e4ff328905cae8806b189d9712aa1c7c322410", "a4c8316d2a4949b5ec871929c737be0fec3bf3dd5719cb1c3d39d8c502111b78" },
        { "c59f9a54feef2efa8f406cba0aed1823bb94068efaed8eee6e519553e840937b", "8996c36c5a7b9f28efe33d51bde982ab91cbb81a168eff74929b031384d19f67" },
        { "86b0c140c46a559aca0564b4f414a319a666ea4056f432334fd0474f691b3aea", "5a570dc71e9392cda649be5cd906955d2888654bdc63c2b9cff69bea72526e2f" },
        { "97a51251a36854844b625132d8c658f9aa2bea4cdd9b04384074b9f1fed1e0c6", "e7000797589e5d34d0c7e104fae6f7db80cd3dc917b81f3e30d07419e2e27639" },
        { "a04006d44245aa648d5fb687e60ec8539475a443652c15c1741be522581973a3", "9df2d2cafb81a7e321f26703a87b3944ebf7e7ccb18573a09ae08b60223d6945" },
        { "292e0dc313204b80b36bac5df877568d92917a811a99a61d4b76b567d6e5d098", "46edadf36ccccf13d7058c1086e1fa7592f654da1481789d6f78ff1f551bcd7b" },
        { "6a40f1006177a9091375e08564e4f0fadcff2874c8fae38f4436ece058bdebf8", "5c69902f953e82cf8b28b3f61c79e7d8b4fe09cc9cb5f5e8344972d7f42d9a5a" },
        { "8350089edf8317f3283b71c5b02e14eb1cee956489e91d44a01d4685bfd4381a", "bba205cc10bf58920265caa325e1828a09610812687b9ab8f52ccc332d3d4266" },
        { "74d1867852e714ae46625fbba1305a332c8b8ac5c05ffeae1b397cfec37c2df0", "89ddfec792323afc96e4234d9fb39844538090bbcb84a53c8e9dc6064dd7fd54" },
        { "356e64726fd5c46804e86e1e8d2c06b661af6e46f920d1615595d9dbcde330e9", "9052a183fcfc4c8e6aa80d8ce87655157e2de841a3e44d0adac18a6237b6a458" },
        { "6ea923831deae8923b222a4ed57f763aebc45e7ffc9639fe91f595347541b5e6", "2bc798fc902dae810958573e25752ba0ffa0fc3f0c6d89f3680be833665a2a13" },
        { "2f80084fcf105552c4333948bfaa74727d429ff1a25f21e95969943243ca86fc", "31fa60746472b0f97c2bd7b003919f7636e926e3accab43432718d8fc936cb74" },
        // Edge cases: clamp(k) = 2^255 - 8 (twice), clamp(k) = 2^254 (twice)
        { "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", "7ea0f7f1e0c72b9690fd3c56e95df40faebfce905b9b622c9794b3d2bfd1da21" },
        { "fbffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", "a251ec06883d121ae788767cd0504686021e17fcda5a61f7463ea4f014d4d11a" },
        { "0500000000000000000000000000000000000000000000000000000000000040", "790c4d02ea3557434c763dd7722de37372ae973a68b7dd74e3fde9607d226f33" },
        { "06000000000000000000000000000000000000000000000000000000000000c0", "ce846865251806d9ec6b2f0ef2ad4242c9848906dc81e78a6b548b4984f75a29" },
    };

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(DirtyKeyVectors))]
    public void DirtyPublicKey_Matches_Monocypher_Reference_Vector(string secretHex, string expectedUHex)
    {
        Assert.Equal(expectedUHex, Elligator2.DirtyPublicKey(Convert.FromHexString(secretHex)).ToHex());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DirtyPublicKey_Behaves_Like_Monocypher_Test_C()
    {
        // Ported from Monocypher test.c "elligator x25519": clearing the 3 lsb gives the clean
        // key; the dirty key differs from the clean one iff the lsb are non-zero; DH is the same.
        for (int i = 0; i < 64; i++)
        {
            var sk1 = Crypto.GeneratePrivateKey();
            sk1[0] = (byte)((sk1[0] & 0xf8) | (i & 7));
            var sk2 = Crypto.GeneratePrivateKey();
            var skc = (byte[])sk1.Clone();
            skc[0] &= 248;

            var pk1 = Crypto.PublicKeyFromPrivate(sk1);
            var pkf = Elligator2.DirtyPublicKey(sk1);
            Assert.Equal(pk1, Elligator2.DirtyPublicKey(skc));
            if ((sk1[0] & 7) == 0)
            {
                Assert.Equal(pk1, pkf);
            }
            else
            {
                Assert.NotEqual(pk1, pkf);
            }
            Assert.Equal(Crypto.Dh(sk2, pk1), Crypto.Dh(sk2, pkf));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void GenerateHiddenKeyPair_Is_Dh_Equivalent_To_The_Clean_Key()
    {
        // Property (Monocypher test.c "elligator key pair"): the peer's DH with the decoded
        // representative equals DH with the clean public key, and our side of the DH matches.
        for (int i = 0; i < 1000; i++)
        {
            var (priv, pub, representative) = Elligator2.GenerateHiddenKeyPair();
            var peerPriv = Crypto.GeneratePrivateKey();
            Assert.Equal(Crypto.PublicKeyFromPrivate(priv), pub);
            var expected = Crypto.Dh(peerPriv, pub);
            Assert.Equal(expected, Crypto.Dh(peerPriv, Elligator2.Decode(representative)));
            Assert.Equal(expected, Crypto.Dh(priv, Crypto.PublicKeyFromPrivate(peerPriv)));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void GenerateHiddenKeyPair_Representatives_Have_Uniform_Bits()
    {
        // Every one of the 256 bits (the two random top bits included) must be set in about half
        // of n = 10 000 representatives. For a fair bit, sigma = sqrt(0.25 / n) = 0.005, so the
        // bound |p - 0.5| < 0.03 is 6 sigma: a false failure has probability < 256 * 2e-9 per run.
        // This catches representative-level bias such as constant padding bits; subgroup bias of
        // the decoded point is covered by GenerateHiddenKeyPair_Uses_Every_Low_Order_Component.
        // Generation runs on all cores (it is ~0.5-1 ms of CPU per pair, dominated by BouncyCastle
        // X25519 and BigInteger exponentiation), which also exercises it from several threads.
        const int n = 10_000;
        var counts = new int[256];
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Parallel.For(0, n, () => new int[256], (_, _, local) =>
        {
            var representative = Elligator2.GenerateHiddenKeyPair().Representative;
            for (int bit = 0; bit < 256; bit++)
            {
                local[bit] += (representative[bit >> 3] >> (bit & 7)) & 1;
            }
            return local;
        }, local =>
        {
            for (int bit = 0; bit < 256; bit++)
            {
                Interlocked.Add(ref counts[bit], local[bit]);
            }
        });
        stopwatch.Stop();
        output.WriteLine($"{n} hidden key pairs in {stopwatch.ElapsedMilliseconds} ms on {Environment.ProcessorCount} cores");

        for (int bit = 0; bit < 256; bit++)
        {
            double p = counts[bit] / (double)n;
            Assert.True(Math.Abs(p - 0.5) < 0.03, $"bit {bit}: frequency {p:F4}");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void GenerateHiddenKeyPair_Uses_Every_Low_Order_Component()
    {
        // The decoded point's low-order component is the private key's 3 lsb: all 8 must occur,
        // otherwise the hidden keys would be distinguishable by subgroup membership.
        var seen = new HashSet<int>();
        for (int i = 0; i < 200 && seen.Count < 8; i++)
        {
            var (priv, pub, representative) = Elligator2.GenerateHiddenKeyPair();
            Assert.Equal(Elligator2.DirtyPublicKey(priv), Elligator2.Decode(representative));
            Assert.Equal(pub, Elligator2.DirtyPublicKey(ClearLowBits(priv)));
            seen.Add(priv[0] & 7);
        }
        Assert.Equal(8, seen.Count);
    }

    private static byte[] ClearLowBits(byte[] key)
    {
        var copy = (byte[])key.Clone();
        copy[0] &= 0xf8;
        return copy;
    }
}
