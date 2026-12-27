// Port of Base/darkplaces/mvm_cmds.c VM_M_crypto_* exposed to CSQC (#633-#637, #641, #643)
// backed by LegacyIdentityStore and live connection crypto state on CsqcClientState.
using VortexArena.Legacy.Crypto;
using VortexArena.QuakeC;

namespace VortexArena.Legacy.Csqc;

public sealed partial class CsqcBuiltins
{
    private void RegisterCrypto()
    {
        Here(633, "crypto_getkeyfp", CryptoGetKeyFp);
        Here(634, "crypto_getidfp", CryptoGetIdFp);
        Here(635, "crypto_getencryptlevel", CryptoGetEncryptLevel);
        Here(636, "crypto_getmykeyfp", CryptoGetMyKeyFp);
        Here(637, "crypto_getmyidfp", CryptoGetMyIdFp);
        Here(641, "crypto_getmyidstatus", CryptoGetMyIdStatus);
        Here(643, "crypto_getidstatus", CryptoGetIdStatus);
    }

    private bool TryResolvePeerCrypto(string address, out PeerCryptoInfo info)
    {
        if (_state.ActivePeerCrypto is { } active
            && !string.IsNullOrEmpty(_state.PeerAddress)
            && string.Equals(
                LegacyIdentityStore.NormalizePeerAddress(address),
                LegacyIdentityStore.NormalizePeerAddress(_state.PeerAddress),
                StringComparison.OrdinalIgnoreCase))
        {
            info = active;
            return true;
        }
        if (_host.IdentityStore is { } store && store.TryGetPeerCrypto(address, out info))
            return true;
        info = default;
        return false;
    }

    // #633 string(string addr) crypto_getkeyfp
    private void CryptoGetKeyFp(QcVm vm)
    {
        Parms(1, "VM_CL_crypto_getkeyfp");
        string address = vm.ArgString(0);
        CheckEmptyString(address);
        if (TryResolvePeerCrypto(address, out PeerCryptoInfo info))
            vm.ReturnString(info.KeyFp);
        else
            vm.ReturnInt(0);
    }

    // #634 string(string addr) crypto_getidfp
    private void CryptoGetIdFp(QcVm vm)
    {
        Parms(1, "VM_CL_crypto_getidfp");
        string address = vm.ArgString(0);
        CheckEmptyString(address);
        if (TryResolvePeerCrypto(address, out PeerCryptoInfo info))
            vm.ReturnString(info.IdFp);
        else
            vm.ReturnInt(0);
    }

    // #635 string(string addr) crypto_getencryptlevel
    private void CryptoGetEncryptLevel(QcVm vm)
    {
        Parms(1, "VM_CL_crypto_getencryptlevel");
        string address = vm.ArgString(0);
        CheckEmptyString(address);
        if (TryResolvePeerCrypto(address, out PeerCryptoInfo info))
            vm.ReturnString(info.EncryptLevelString);
        else
            vm.ReturnInt(0);
    }

    // #636 string(float i) crypto_getmykeyfp
    private void CryptoGetMyKeyFp(QcVm vm)
    {
        Parms(1, "VM_CL_crypto_getmykeyfp");
        int slot = ArgInt(0);
        string? fp = _host.IdentityStore is { } store
            ? store.GetMyKeyFp(slot)
            : (slot is >= 0 and < LegacyIdentityStore.MaxSlots ? "" : null);
        ReturnStringOrNull(fp);
    }

    // #637 string(float i) crypto_getmyidfp
    private void CryptoGetMyIdFp(QcVm vm)
    {
        Parms(1, "VM_CL_crypto_getmyidfp");
        int slot = ArgInt(0);
        string? fp = _host.IdentityStore is { } store
            ? store.GetMyIdFp(slot)
            : (slot is >= 0 and < LegacyIdentityStore.MaxSlots ? "" : null);
        ReturnStringOrNull(fp);
    }

    // #641 float(float i) crypto_getmyidstatus
    private void CryptoGetMyIdStatus(QcVm vm)
    {
        Parms(1, "VM_CL_crypto_getmyidstatus");
        int slot = ArgInt(0);
        int status = _host.IdentityStore is { } store
            ? store.GetMyIdStatus(slot)
            : (slot is >= 0 and < LegacyIdentityStore.MaxSlots ? 0 : -1);
        vm.ReturnFloat(status);
    }

    // #643 float(string addr) crypto_getidstatus
    private void CryptoGetIdStatus(QcVm vm)
    {
        Parms(1, "VM_CL_crypto_getidstatus");
        string address = vm.ArgString(0);
        CheckEmptyString(address);
        vm.ReturnFloat(TryResolvePeerCrypto(address, out PeerCryptoInfo info) ? info.IdStatus : 0);
    }
}
