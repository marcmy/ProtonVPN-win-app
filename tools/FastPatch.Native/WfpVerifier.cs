using System.Runtime.InteropServices;

namespace ProtonVPN.FastPatch.Native;

internal sealed record WfpFilterSummary(
    Guid ProviderKey,
    Guid SublayerKey,
    Guid LayerKey,
    uint Flags,
    uint ActionType,
    uint NumFilterConditions);

internal sealed record WfpVerificationResult(
    bool IsVerified,
    bool QuerySucceeded,
    int PermanentSublayerFilterCount,
    bool HasIpv4Block,
    bool HasIpv6ConnectBlock,
    bool HasIpv6RecvBlock,
    string? FailureReason);

internal interface IWfpVerifier
{
    WfpVerificationResult VerifyProtonPersistentBlock();
}

internal sealed class WfpVerifier : IWfpVerifier
{
    internal static readonly Guid ProtonPermanentProviderGuid = new("20865f68-0b04-44da-bb83-2238622540fa");
    internal static readonly Guid ProtonPermanentSublayerGuid = new("aa867e71-5765-4be3-9399-581585c226ce");

    internal static readonly Guid LayerAleAuthConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    internal static readonly Guid LayerAleAuthConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
    internal static readonly Guid LayerAleAuthRecvAcceptV6 = new("a3b42c97-9f04-4672-b87e-cee9c483257f");

    internal const uint FwpmFilterFlagPersistent = 0x00000001;
    internal const uint FwpmFilterFlagDisabled = 0x00000020;
    internal const uint FwpActionBlock = 0x00001001; // FWP_ACTION_FLAG_TERMINATING (0x1000) | 0x0001

    private const uint RpcCAuthnWinnt = 10;
    private const uint ErrorSuccess = 0;

    // 64-bit FWPM_FILTER0 field offsets (Windows SDK fwpmtypes.h)
    private const int OffsetFlags = 32;
    private const int OffsetProviderKeyPtr = 40;
    private const int OffsetLayerKey = 64;
    private const int OffsetSubLayerKey = 80;
    private const int OffsetNumFilterConditions = 112;
    private const int OffsetActionType = 128;

    public WfpVerificationResult VerifyProtonPersistentBlock()
    {
        if (IntPtr.Size != 8)
        {
            return new WfpVerificationResult(
                IsVerified: false,
                QuerySucceeded: false,
                PermanentSublayerFilterCount: 0,
                HasIpv4Block: false,
                HasIpv6ConnectBlock: false,
                HasIpv6RecvBlock: false,
                FailureReason: "WFP verifier requires a 64-bit Windows process.");
        }

        uint status = FwpmEngineOpen0(null, RpcCAuthnWinnt, IntPtr.Zero, IntPtr.Zero, out IntPtr engineHandle);
        if (status != ErrorSuccess || engineHandle == IntPtr.Zero)
        {
            return new WfpVerificationResult(
                IsVerified: false,
                QuerySucceeded: false,
                PermanentSublayerFilterCount: 0,
                HasIpv4Block: false,
                HasIpv6ConnectBlock: false,
                HasIpv6RecvBlock: false,
                FailureReason: $"FwpmEngineOpen0 failed with 0x{status:X8}.");
        }

        IntPtr enumHandle = IntPtr.Zero;
        try
        {
            status = FwpmFilterCreateEnumHandle0(engineHandle, IntPtr.Zero, out enumHandle);
            if (status != ErrorSuccess || enumHandle == IntPtr.Zero)
            {
                return new WfpVerificationResult(
                    IsVerified: false,
                    QuerySucceeded: false,
                    PermanentSublayerFilterCount: 0,
                    HasIpv4Block: false,
                    HasIpv6ConnectBlock: false,
                    HasIpv6RecvBlock: false,
                    FailureReason: $"FwpmFilterCreateEnumHandle0 failed with 0x{status:X8}.");
            }

            List<WfpFilterSummary> filters = [];
            while (true)
            {
                status = FwpmFilterEnum0(engineHandle, enumHandle, 256, out IntPtr entriesPtr, out uint numReturned);
                if (status != ErrorSuccess)
                {
                    return new WfpVerificationResult(
                        IsVerified: false,
                        QuerySucceeded: false,
                        PermanentSublayerFilterCount: 0,
                        HasIpv4Block: false,
                        HasIpv6ConnectBlock: false,
                        HasIpv6RecvBlock: false,
                        FailureReason: $"FwpmFilterEnum0 failed with 0x{status:X8}.");
                }

                if (numReturned == 0 || entriesPtr == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    for (int i = 0; i < (int)numReturned; i++)
                    {
                        IntPtr filterPtr = Marshal.ReadIntPtr(entriesPtr, i * IntPtr.Size);
                        if (filterPtr == IntPtr.Zero)
                        {
                            continue;
                        }

                        filters.Add(ReadFilterSummary(filterPtr));
                    }
                }
                finally
                {
                    FwpmFreeMemory0(ref entriesPtr);
                }
            }

            return EvaluateFilters(filters);
        }
        finally
        {
            if (enumHandle != IntPtr.Zero)
            {
                _ = FwpmFilterDestroyEnumHandle0(engineHandle, enumHandle);
            }

            _ = FwpmEngineClose0(engineHandle);
        }
    }

    internal static WfpVerificationResult EvaluateFilters(IReadOnlyList<WfpFilterSummary> filters)
    {
        int permanentSublayerCount = 0;
        bool hasIpv4Block = false;
        bool hasIpv6ConnectBlock = false;
        bool hasIpv6RecvBlock = false;

        foreach (WfpFilterSummary filter in filters)
        {
            if (filter.ProviderKey != ProtonPermanentProviderGuid ||
                filter.SublayerKey != ProtonPermanentSublayerGuid)
            {
                continue;
            }

            permanentSublayerCount++;

            bool isPersistentFullBlock =
                (filter.Flags & FwpmFilterFlagPersistent) != 0 &&
                (filter.Flags & FwpmFilterFlagDisabled) == 0 &&
                filter.ActionType == FwpActionBlock &&
                filter.NumFilterConditions == 0;

            if (!isPersistentFullBlock)
            {
                continue;
            }

            if (filter.LayerKey == LayerAleAuthConnectV4)
            {
                hasIpv4Block = true;
            }
            else if (filter.LayerKey == LayerAleAuthConnectV6)
            {
                hasIpv6ConnectBlock = true;
            }
            else if (filter.LayerKey == LayerAleAuthRecvAcceptV6)
            {
                hasIpv6RecvBlock = true;
            }
        }

        bool isVerified = hasIpv4Block && hasIpv6ConnectBlock && hasIpv6RecvBlock;
        string? failureReason = isVerified
            ? null
            : $"Missing persistent full-layer block filters in Proton permanent sublayer (Total={permanentSublayerCount}, IPv4={hasIpv4Block}, IPv6Connect={hasIpv6ConnectBlock}, IPv6Recv={hasIpv6RecvBlock}).";

        return new WfpVerificationResult(
            IsVerified: isVerified,
            QuerySucceeded: true,
            PermanentSublayerFilterCount: permanentSublayerCount,
            HasIpv4Block: hasIpv4Block,
            HasIpv6ConnectBlock: hasIpv6ConnectBlock,
            HasIpv6RecvBlock: hasIpv6RecvBlock,
            FailureReason: failureReason);
    }

    private static WfpFilterSummary ReadFilterSummary(IntPtr filterPtr)
    {
        uint flags = unchecked((uint)Marshal.ReadInt32(filterPtr, OffsetFlags));
        IntPtr providerKeyPtr = Marshal.ReadIntPtr(filterPtr, OffsetProviderKeyPtr);
        Guid providerKey = providerKeyPtr != IntPtr.Zero ? ReadGuid(providerKeyPtr) : Guid.Empty;
        Guid layerKey = ReadGuid(IntPtr.Add(filterPtr, OffsetLayerKey));
        Guid sublayerKey = ReadGuid(IntPtr.Add(filterPtr, OffsetSubLayerKey));
        uint numConditions = unchecked((uint)Marshal.ReadInt32(filterPtr, OffsetNumFilterConditions));
        uint actionType = unchecked((uint)Marshal.ReadInt32(filterPtr, OffsetActionType));

        return new WfpFilterSummary(
            ProviderKey: providerKey,
            SublayerKey: sublayerKey,
            LayerKey: layerKey,
            Flags: flags,
            ActionType: actionType,
            NumFilterConditions: numConditions);
    }

    private static Guid ReadGuid(IntPtr ptr)
    {
        Span<byte> bytes = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            bytes[i] = Marshal.ReadByte(ptr, i);
        }

        return new Guid(bytes);
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(
        string? serverName,
        uint authnService,
        IntPtr authIdentity,
        IntPtr session,
        out IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engineHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterCreateEnumHandle0(
        IntPtr engineHandle,
        IntPtr enumTemplate,
        out IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterEnum0(
        IntPtr engineHandle,
        IntPtr enumHandle,
        uint numEntriesRequested,
        out IntPtr entries,
        out uint numEntriesReturned);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDestroyEnumHandle0(
        IntPtr engineHandle,
        IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr p);
}
