using System.Text;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vfs;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Downloads;
using VortexArena.Legacy.Menu;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;
using VortexArena.Tests.QuakeC;
using Xunit;

namespace VortexArena.Tests.Legacy;

public sealed class LegacyCryptoBuiltinsTests
{
    private sealed class CapturingUriFetcher : ILegacyUriFetcher
    {
        private readonly string _replyText;
        public List<LegacyUriRequest> Requests { get; } = new();

        public CapturingUriFetcher(string replyText = "V 1\nP 42\n")
        {
            _replyText = replyText;
        }

        public Task<LegacyUriResult> FetchAsync(LegacyUriRequest request, CancellationToken cancel)
        {
            lock (Requests)
                Requests.Add(request);
            return Task.FromResult(new LegacyUriResult(LegacyUriStatus.Ok, Encoding.UTF8.GetBytes(_replyText), null));
        }
    }

    private static (LegacyIdentityStore Store, D0AuthorityKeyPair Ca, D0Identity SignedId) CreateSignedIdentityStore()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        D0Identity id = ca.SignIdentity(D0BlindId.GenerateIdentity(ca.PublicKey));
        var store = new LegacyIdentityStore();
        store.SaveAuthorityKey(ca.PublicKey, slot: 0);
        store.SaveIdentity(id, slot: 0);
        return (store, ca, id);
    }

    [Fact]
    public void MenuHost_CryptoBuiltins_ReturnRealFingerprintsStatusesAndPeerCrypto()
    {
        var (store, ca, id) = CreateSignedIdentityStore();
        const string peerAddr = "198.51.100.42:26000";
        var peer = new PeerCryptoInfo(ca.PublicKey.Fingerprint, id.Fingerprint, 2, 3, true);
        store.RecordPeerCrypto(peerAddr, peer);

        using var rig = new MenuRig();
        var a = new MenuAsm();

        int addr = a.Text(peerAddr);
        int unknownAddr = a.Text("198.51.100.99:26000");
        int extCryptoName = a.Text("DP_CRYPTO");
        int extShaName = a.Text("DP_QC_DIGEST_SHA256");
        int c0 = a.Const(0);
        int c1 = a.Const(1);
        int c99 = a.Const(99);

        int extCrypto = a.F("ext_crypto");
        int extSha = a.F("ext_sha");
        int peerKeyFp = a.S("peer_keyfp");
        int peerIdFp = a.S("peer_idfp");
        int peerEnc = a.S("peer_enc");
        int peerStatus = a.F("peer_status");
        int unknownKeyFp = a.F("unknown_keyfp");
        int myKeyFp0 = a.S("my_keyfp0");
        int myIdFp0 = a.S("my_idfp0");
        int myStatus0 = a.F("my_status0");
        int myIdFp1 = a.S("my_idfp1");
        int myStatus1 = a.F("my_status1");
        int myKeyOut = a.F("my_key_out");
        int myStatusOut = a.F("my_status_out");

        a.Begin("m_draw");
        a.Get(1, extCrypto, extCryptoName);    // checkextension("DP_CRYPTO")
        a.Get(1, extSha, extShaName);          // checkextension("DP_QC_DIGEST_SHA256")
        a.Get(633, peerKeyFp, addr);           // crypto_getkeyfp
        a.Get(634, peerIdFp, addr);            // crypto_getidfp
        a.Get(635, peerEnc, addr);             // crypto_getencryptlevel
        a.Get(643, peerStatus, addr);          // crypto_getidstatus
        a.Get(633, unknownKeyFp, unknownAddr); // unknown peer -> null string handle
        a.Get(636, myKeyFp0, c0);              // crypto_getmykeyfp(0)
        a.Get(637, myIdFp0, c0);               // crypto_getmyidfp(0)
        a.Get(641, myStatus0, c0);             // crypto_getmyidstatus(0) -> 2 (CA-signed)
        a.Get(637, myIdFp1, c1);               // empty slot -> ""
        a.Get(641, myStatus1, c1);             // empty slot -> 0
        a.Get(636, myKeyOut, c99);             // out-of-range -> null handle
        a.Get(641, myStatusOut, c99);          // out-of-range -> -1
        // Zone strings (#56 strzone) so temp strings survive past m_draw return.
        foreach (int s in new[] { peerKeyFp, peerIdFp, peerEnc, myKeyFp0, myIdFp0, myIdFp1 })
        {
            a.Call(56, s);
            a.B.Emit(QcOp.StoreF, ProgsFile.OfsReturn, s);
        }
        a.End();

        MenuHost host = rig.Load(a, new MenuHostOptions { IdentityStore = store });
        Assert.True(host.DrawFrame(640, 480), host.Faults.Count > 0 ? host.Faults[0].Message : "");

        Assert.Equal(1, rig.Float("ext_crypto"));
        Assert.Equal(1, rig.Float("ext_sha"));
        Assert.Equal(ca.PublicKey.Fingerprint, rig.String("peer_keyfp"));
        Assert.Equal(id.Fingerprint, rig.String("peer_idfp"));
        Assert.Equal("3 AES256", rig.String("peer_enc"));
        Assert.Equal(2, rig.Float("peer_status"));
        Assert.Equal(0, rig.Handle("unknown_keyfp"));
        Assert.Equal(ca.PublicKey.Fingerprint, rig.String("my_keyfp0"));
        Assert.Equal(id.Fingerprint, rig.String("my_idfp0"));
        Assert.Equal(2, rig.Float("my_status0"));
        Assert.Equal("", rig.String("my_idfp1"));
        Assert.Equal(0, rig.Float("my_status1"));
        Assert.Equal(0, rig.Handle("my_key_out"));
        Assert.Equal(-1, rig.Float("my_status_out"));
    }

    [Fact]
    public async Task MenuHost_CryptoUriPost_SignsBodyWithX_D0_Blind_ID_Detached_Signature_AndDeliversCallback()
    {
        var (store, ca, id) = CreateSignedIdentityStore();
        var fetcher = new CapturingUriFetcher("V 1\nP 777\n");
        var limits = new LegacyUriLimits { Enabled = true };
        using var requests = new LegacyUriRequests(limits, fetcher) { IdentityStore = store };

        using var rig = new MenuRig();
        var a = new MenuAsm();

        int url = a.Text("https://stats.xonotic.org/player/me");
        int contentType = a.Text("text/plain");
        int body = a.Text("V 1\nR VortexArena\n");
        int cbId = a.Const(1001);
        int bufHandle = a.Const(-1); // raw string post (bufhandle < 0)
        int keyId = a.Const(0);      // slot 0 signed!

        int started = a.F("started");
        int cbCalls = a.F("cb_calls");
        int cbGotId = a.F("cb_id");
        int cbStatus = a.F("cb_status");
        int cbData = a.S("cb_data");
        int one = a.Const(1);

        a.Begin("URI_Get_Callback");
        a.B.Emit(QcOp.AddF, cbCalls, one, cbCalls);
        a.Parm(0, cbGotId);
        a.Parm(1, cbStatus);
        a.Parm(2, cbData);
        a.Call(56, cbData);
        a.B.Emit(QcOp.StoreF, ProgsFile.OfsReturn, cbData);
        a.End();

        a.Begin("m_draw");
        // #513 uri_get(url, id, content_type, data, bufhandle, keyid) -> 6-arg signed crypto_uri_postbuf!
        a.Get(513, started, url, cbId, contentType, body, bufHandle, keyId);
        a.End();

        MenuHost host = rig.Load(a, new MenuHostOptions { IdentityStore = store, UriRequests = requests });
        Assert.True(host.DrawFrame(640, 480), host.Faults.Count > 0 ? host.Faults[0].Message : "");
        // DarkPlaces VM_uri_get writes PRVM_G_INT(OFS_RETURN) = 1 (truthy int bit-pattern 1).
        Assert.Equal(1, rig.Handle("started"));

        // Deliver async reply to MenuHost URI_Get_Callback.
        int delivered = 0;
        for (int i = 0; i < 50 && delivered == 0; i++)
        {
            delivered += host.DeliverUriReplies();
            if (delivered == 0)
                await Task.Delay(5);
        }

        Assert.Equal(1, delivered);
        Assert.Equal(1, rig.Float("cb_calls"));
        Assert.Equal(1001, rig.Float("cb_id"));
        Assert.Equal(0, rig.Float("cb_status"));
        Assert.Equal("V 1\nP 777\n", rig.String("cb_data"));

        LegacyUriRequest sentReq = Assert.Single(fetcher.Requests);
        Assert.Equal("https://stats.xonotic.org/player/me", sentReq.Url.AbsoluteUri);
        Assert.Equal("text/plain", sentReq.PostContentType);
        Assert.NotNull(sentReq.PostBody);
        Assert.False(string.IsNullOrEmpty(sentReq.DetachedSignatureHeader));

        // Verify the detached signature header cryptographically against the exact POST bytes.
        Assert.True(D0BlindId.VerifyDetached(
            sentReq.PostBody!,
            sentReq.DetachedSignatureHeader!,
            ca.PublicKey,
            out string signerFp,
            out D0KeyStatus signerStatus));
        Assert.Equal(id.Fingerprint, signerFp);
        Assert.Equal(D0KeyStatus.Signed, signerStatus);
    }

    [Fact]
    public async Task CsqcHost_CryptoBuiltins_Sha256Digest_AndSignedUriPost_WorkEndToEnd()
    {
        var (store, ca, id) = CreateSignedIdentityStore();
        var fetcher = new CapturingUriFetcher("V 1\nOK\n");
        using var requests = new LegacyUriRequests(new LegacyUriLimits { Enabled = true }, fetcher) { IdentityStore = store };

        string tempDir = Path.Combine(Path.GetTempPath(), "va-csqc-crypto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "placeholder.txt"), "x");

        try
        {
            using var vfs = new VirtualFileSystem();
            Assert.True(vfs.Mount(tempDir));
            var cvars = new CvarService();
            var interp = new ConfigInterpreter(cvars, p => vfs.Exists(p) ? vfs.ReadText(p) : null);
            var services = new LegacyQcHost(cvars, vfs);
            var console = new CsqcConsole(interp, services);
            var presentation = new NullLegacyPresentation { FileExists = services.FileExists };
            var state = new CsqcClientState
            {
                PeerAddress = "198.51.100.7:26000",
                ActivePeerCrypto = new PeerCryptoInfo(ca.PublicKey.Fingerprint, id.Fingerprint, 2, 2, true),
            };
            state.ApplyServerInfo(new DpServerInfo
            {
                Protocol = DpProtocol.ProtocolNumberDp7,
                MaxClients = 8,
                GameType = 1,
                WorldMessage = "CryptoTest",
                Models = new[] { "", "maps/test.bsp" },
                Sounds = new[] { "" },
            });
            state.SetView(1);

            // Build a small CSQC program testing #633..#637, #641, #643, digest_hex("SHA256", ...), and 6-arg #513 uri_get.
            var b = new ProgsBuilder();
            b.Int(0, "self", QcType.Entity);
            b.Float(0, "time");

            int addr = b.Int(b.String("198.51.100.7:26000"), null, QcType.String);
            int shaAlgo = b.Int(b.String("SHA256"), null, QcType.String);
            int shaInput = b.Int(b.String("hello"), null, QcType.String);
            int url = b.Int(b.String("https://stats.xonotic.org/player/me"), null, QcType.String);
            int ct = b.Int(b.String("text/plain"), null, QcType.String);
            int postBody = b.Int(b.String("V 1\nCSQC\n"), null, QcType.String);
            int c0 = b.Float(0);
            int cNeg1 = b.Float(-1);
            int c77 = b.Float(77);

            int peerKeyFp = b.Int(0, "peer_keyfp", QcType.String);
            int peerIdFp = b.Int(0, "peer_idfp", QcType.String);
            int peerEnc = b.Int(0, "peer_enc", QcType.String);
            int peerStatus = b.Float(0, "peer_status");
            int myKeyFp = b.Int(0, "my_keyfp", QcType.String);
            int myIdFp = b.Int(0, "my_idfp", QcType.String);
            int myStatus = b.Float(0, "my_status");
            int shaOut = b.Int(0, "sha_out", QcType.String);
            int postStarted = b.Float(0, "post_started");
            int cbStatus = b.Float(-99, "cb_status");

            var builtins = new Dictionary<int, int>();
            int Builtin(int n)
            {
                if (!builtins.TryGetValue(n, out int fn))
                    builtins[n] = fn = b.Builtin("b" + n, n);
                return fn;
            }
            void CallGet(int n, int dst, params int[] args)
            {
                int fn = Builtin(n);
                for (int i = 0; i < args.Length; i++)
                    b.Emit(QcOp.StoreF, args[i], ProgsFile.OfsParm0 + i * 3);
                b.EmitRaw((int)QcOp.Call0 + args.Length, fn);
                b.Emit(QcOp.StoreF, ProgsFile.OfsReturn, dst);
            }

            b.Function("CSQC_UpdateView");
            b.Emit(QcOp.Done);

            b.Function("URI_Get_Callback");
            b.Emit(QcOp.StoreF, ProgsFile.OfsParm0 + 3, cbStatus);
            b.Emit(QcOp.Done);

            b.Function("CSQC_Init");
            CallGet(633, peerKeyFp, addr);
            CallGet(634, peerIdFp, addr);
            CallGet(635, peerEnc, addr);
            CallGet(643, peerStatus, addr);
            CallGet(636, myKeyFp, c0);
            CallGet(637, myIdFp, c0);
            CallGet(641, myStatus, c0);
            CallGet(639, shaOut, shaAlgo, shaInput); // digest_hex("SHA256", "hello")
            CallGet(513, postStarted, url, c77, ct, postBody, cNeg1, c0); // 6-arg signed POST
            // Zone string globals (#118 strzone in CSQC) so temp strings persist after CSQC_Init.
            foreach (int s in new[] { peerKeyFp, peerIdFp, peerEnc, myKeyFp, myIdFp, shaOut })
                CallGet(118, s, s);
            b.Emit(QcOp.Done);

            byte[] progs = b.Build();
            using var host = new CsqcHost(
                progs,
                progs.Length,
                Crc16.Block(progs),
                services,
                console,
                presentation,
                state,
                new CsqcHostOptions { IdentityStore = store, UriRequests = requests });

            Assert.True(host.Init(), host.FaultMessage);

            string GlobalStr(string name) => host.Vm.GetString(host.Vm.GlobalInt(host.Vm.FindGlobal(name)!.Offset));
            float GlobalFlt(string name) => host.Vm.GlobalFloat(host.Vm.FindGlobal(name)!.Offset);

            Assert.Equal(ca.PublicKey.Fingerprint, GlobalStr("peer_keyfp"));
            Assert.Equal(id.Fingerprint, GlobalStr("peer_idfp"));
            Assert.Equal("2 AES256", GlobalStr("peer_enc"));
            Assert.Equal(2, GlobalFlt("peer_status"));
            Assert.Equal(ca.PublicKey.Fingerprint, GlobalStr("my_keyfp"));
            Assert.Equal(id.Fingerprint, GlobalStr("my_idfp"));
            Assert.Equal(2, GlobalFlt("my_status"));
            // Known SHA-256 of "hello".
            Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", GlobalStr("sha_out"));
            // DarkPlaces VM_uri_get writes PRVM_G_INT(OFS_RETURN) = 1 (truthy int bit-pattern 1).
            Assert.Equal(1, host.Vm.GlobalInt(host.Vm.FindGlobal("post_started")!.Offset));

            int delivered = 0;
            for (int i = 0; i < 50 && delivered == 0; i++)
            {
                delivered += host.DeliverUriReplies();
                if (delivered == 0)
                    await Task.Delay(5);
            }
            Assert.Equal(1, delivered);
            Assert.Equal(0, GlobalFlt("cb_status"));

            LegacyUriRequest sentReq = Assert.Single(fetcher.Requests);
            Assert.False(string.IsNullOrEmpty(sentReq.DetachedSignatureHeader));
            Assert.True(D0BlindId.VerifyDetached(sentReq.PostBody!, sentReq.DetachedSignatureHeader!, ca.PublicKey, out string fp, out D0KeyStatus st));
            Assert.Equal(id.Fingerprint, fp);
            Assert.Equal(D0KeyStatus.Signed, st);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LegacyConsole_CryptoCommands_GenerateInspectReload_AndBlockRemoteSessionOrigin()
    {
        using var rig = new MenuRig();
        var store = new LegacyIdentityStore(Path.Combine(rig.Root, "crypto"));
        rig.Console.IdentityStore = store;

        // Remote session origin MUST NOT be allowed to run crypto_keygen!
        rig.Console.BeginSession();
        rig.Console.EnterSession();
        rig.Console.ExecuteNow("crypto_keygen 0");
        rig.Console.LeaveSession();
        Assert.Null(store.GetIdentity(0));

        // Player-invoked crypto_keygen generates slot 0 and prints ONLY public fingerprint (never secret material).
        rig.Console.ExecuteNow("crypto_keygen 0");
        D0Identity? created = store.GetIdentity(0);
        Assert.NotNull(created);
        Assert.Contains(created!.Fingerprint, rig.Printed.ToString());

        // crypto_keys inspects loaded keys cleanly.
        rig.Printed.Clear();
        rig.Console.ExecuteNow("crypto_keys");
        string keysOutput = rig.Printed.ToString();
        Assert.Contains(created.Fingerprint, keysOutput);
        Assert.DoesNotContain(Convert.ToHexString(created.ToSecretBytes())[..24], keysOutput, StringComparison.OrdinalIgnoreCase);

        // crypto_reload reloads persisted key from disk without error.
        rig.Console.ExecuteNow("crypto_reload");
        Assert.Equal(created.Fingerprint, store.GetMyIdFp(0));
    }
}
