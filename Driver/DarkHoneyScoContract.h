#pragma once

/* Shared Windows user/kernel ABI. Include Windows.h + winioctl.h in user mode,
 * or ntddk.h in kernel mode before this header. All integers are little-endian.
 * No phone number, audio transcript, credential, or AT command crosses this ABI.
 */
#include <guiddef.h>

#define DHSCO_ABI_VERSION 1u
#define DHSCO_MAX_AUDIO_PACKET_BYTES 4096u

/* Private local Bluetooth service: never match the remote HFP AG 0x111f UUID. */
DEFINE_GUID(GUID_DARKHONEY_SCO_LOCAL_SERVICE,
    0xa7e81487, 0x8239, 0x4b38, 0xa7, 0xa1, 0x82, 0x67, 0xc7, 0x55, 0x9f, 0x34);
DEFINE_GUID(GUID_DEVINTERFACE_DARKHONEY_SCO,
    0x0f629e50, 0x1545, 0x46f5, 0xb9, 0x07, 0xdb, 0x19, 0xe7, 0x36, 0x98, 0x08);

#define IOCTL_DHSCO_GET_CAPABILITIES CTL_CODE(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_READ_DATA)
#define IOCTL_DHSCO_GET_STATE        CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_READ_DATA)
#define IOCTL_DHSCO_BIND_TARGET      CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)
#define IOCTL_DHSCO_REGISTER_SERVER  CTL_CODE(FILE_DEVICE_UNKNOWN, 0x803, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)
#define IOCTL_DHSCO_STOP_AUDIO       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x804, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)
#define IOCTL_DHSCO_READ_AUDIO       CTL_CODE(FILE_DEVICE_UNKNOWN, 0x805, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)
#define IOCTL_DHSCO_WRITE_AUDIO      CTL_CODE(FILE_DEVICE_UNKNOWN, 0x806, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)
#define IOCTL_DHSCO_POLL_CHANNEL     CTL_CODE(FILE_DEVICE_UNKNOWN, 0x807, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)

/* ImplementedFeatures advertises completed code paths; EnabledFeatures is the
 * subset permitted by this build/runtime policy. Neither means a live call.
 */
#define DHSCO_FEATURE_QUERY_CAPABILITIES 0x0000000000000001ull
#define DHSCO_FEATURE_QUERY_STATE        0x0000000000000002ull
#define DHSCO_FEATURE_BIND_TARGET        0x0000000000000004ull
#define DHSCO_FEATURE_SCO_SERVER         0x0000000000000008ull
#define DHSCO_FEATURE_RECEIVE_AUDIO      0x0000000000000010ull
#define DHSCO_FEATURE_TRANSMIT_AUDIO     0x0000000000000020ull

#define DHSCO_SCO_SUPPORT_UNKNOWN       0u
#define DHSCO_SCO_SUPPORT_NOT_SUPPORTED 1u
#define DHSCO_SCO_SUPPORT_SUPPORTED     2u

#define DHSCO_DEVICE_NOT_STARTED 0u
#define DHSCO_DEVICE_READY       1u
#define DHSCO_DEVICE_STOPPING    2u
#define DHSCO_DEVICE_REMOVED     3u

#define DHSCO_AUDIO_UNBOUND     0u
#define DHSCO_AUDIO_BOUND       1u
#define DHSCO_AUDIO_REGISTERED  2u
#define DHSCO_AUDIO_OPENING     3u
#define DHSCO_AUDIO_STREAMING   4u
#define DHSCO_AUDIO_CLOSED      5u
#define DHSCO_AUDIO_BLOCKED     6u
#define DHSCO_AUDIO_ERROR       7u
#define DHSCO_AUDIO_CHANNEL_READY 8u /* Negotiated link only; not verified PCM. */

#pragma pack(push, 8)

typedef struct _DHSCO_HEADER {
    ULONG Size;
    ULONG Version;
} DHSCO_HEADER; /* 8 bytes */

typedef struct _DHSCO_CAPABILITIES {
    DHSCO_HEADER Header;
    ULONGLONG ImplementedFeatures;
    ULONGLONG EnabledFeatures;
    ULONG BluetoothInterfaceVersion;
    ULONG ScoHardwareSupport;
    LONG LastScoSystemInfoStatus; /* NTSTATUS bit pattern, not a Win32 error */
    ULONG Reserved;
} DHSCO_CAPABILITIES; /* 40 bytes */

typedef struct _DHSCO_STATE {
    DHSCO_HEADER Header;
    ULONG DeviceState;
    ULONG AudioState;
    ULONGLONG BindingGeneration;
    ULONGLONG ReceivedBytes;
    ULONGLONG TransmittedBytes;
    ULONGLONG DroppedReceivePackets;
    ULONG BindingPresent;
    LONG LastOperationStatus;
    ULONGLONG Reserved;
} DHSCO_STATE; /* 64 bytes; contains no Bluetooth address or call identifier */

typedef struct _DHSCO_BIND_TARGET {
    DHSCO_HEADER Header;
    ULONGLONG BluetoothAddress; /* lower 48 bits; nonzero, upper 16 bits zero */
    GUID CallBindingId;         /* opaque caller-provided current-call binding */
    ULONGLONG ExpectedGeneration;
    ULONG Flags;               /* V1 must be zero */
    ULONG Reserved;
} DHSCO_BIND_TARGET; /* 48 bytes; binding alone never opens SCO */

typedef struct _DHSCO_BOUND_REQUEST {
    DHSCO_HEADER Header;
    ULONGLONG ExpectedGeneration;
} DHSCO_BOUND_REQUEST; /* 16 bytes */

/* Additive channel-only diagnostic. POLL_CHANNEL takes DHSCO_BOUND_REQUEST.
 * Check OperationStatus even when the IOCTL succeeds. No audio or handles.
 */
#define DHSCO_CHANNEL_WAITING  1u
#define DHSCO_CHANNEL_RESPONSE 2u
#define DHSCO_CHANNEL_QUERY    3u
#define DHSCO_CHANNEL_READY    4u
#define DHSCO_CHANNEL_CLEANUP  5u

typedef struct _DHSCO_CHANNEL_REPORT {
    DHSCO_HEADER Header;
    ULONG Stage;
    LONG OperationStatus;
    LONG SubmissionStatus;
    LONG BrbStatus;
    ULONG BluetoothStatus;
    ULONG LinkType;
    ULONG PacketType;
    ULONG ContentFormat;
    ULONG TransmitBandwidth;
    ULONG ReceiveBandwidth;
    ULONG TransferUnit;
    ULONG ChannelFlags;
} DHSCO_CHANNEL_REPORT; /* 56 bytes */

typedef struct _DHSCO_AUDIO_PACKET {
    DHSCO_HEADER Header;
    ULONGLONG ExpectedGeneration;
    ULONG DataLength;
    ULONG Flags; /* V1 must be zero; Data follows, at most 4096 bytes */
    UCHAR Data[1];
} DHSCO_AUDIO_PACKET; /* data offset 24; Header.Size includes actual data bytes */

#pragma pack(pop)

/* Requests use Header.Size equal to their complete buffer length and Version=1.
 * GET_CAPABILITIES and GET_STATE accept only DHSCO_HEADER as input and return
 * their respective fixed output structures. BIND_TARGET returns DHSCO_STATE.
 * REGISTER_SERVER / STOP_AUDIO accept DHSCO_BOUND_REQUEST, return DHSCO_STATE.
 * Audio operations are unavailable unless the corresponding EnabledFeatures
 * bit is set; STATUS_NOT_SUPPORTED is a failure, never an accepted operation.
 * GET_STATE's generation must match every state-changing/audio request.
 * Closing the exclusive handle invalidates the binding and stops audio; no
 * code in this driver sends AT commands or hangs up a telephone call.
 */

#if defined(C_ASSERT)
C_ASSERT(sizeof(DHSCO_HEADER) == 8);
C_ASSERT(sizeof(DHSCO_CAPABILITIES) == 40);
C_ASSERT(sizeof(DHSCO_STATE) == 64);
C_ASSERT(sizeof(DHSCO_BIND_TARGET) == 48);
C_ASSERT(sizeof(DHSCO_BOUND_REQUEST) == 16);
C_ASSERT(sizeof(DHSCO_CHANNEL_REPORT) == 56);
C_ASSERT(FIELD_OFFSET(DHSCO_AUDIO_PACKET, Data) == 24);
C_ASSERT(FIELD_OFFSET(DHSCO_CAPABILITIES, ImplementedFeatures) == 8);
C_ASSERT(FIELD_OFFSET(DHSCO_CAPABILITIES, EnabledFeatures) == 16);
C_ASSERT(FIELD_OFFSET(DHSCO_CAPABILITIES, BluetoothInterfaceVersion) == 24);
C_ASSERT(FIELD_OFFSET(DHSCO_CAPABILITIES, ScoHardwareSupport) == 28);
C_ASSERT(FIELD_OFFSET(DHSCO_CAPABILITIES, LastScoSystemInfoStatus) == 32);
C_ASSERT(FIELD_OFFSET(DHSCO_CAPABILITIES, Reserved) == 36);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, DeviceState) == 8);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, AudioState) == 12);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, BindingGeneration) == 16);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, ReceivedBytes) == 24);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, TransmittedBytes) == 32);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, DroppedReceivePackets) == 40);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, BindingPresent) == 48);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, LastOperationStatus) == 52);
C_ASSERT(FIELD_OFFSET(DHSCO_STATE, Reserved) == 56);
C_ASSERT(FIELD_OFFSET(DHSCO_BIND_TARGET, BluetoothAddress) == 8);
C_ASSERT(FIELD_OFFSET(DHSCO_BIND_TARGET, CallBindingId) == 16);
C_ASSERT(FIELD_OFFSET(DHSCO_BIND_TARGET, ExpectedGeneration) == 32);
C_ASSERT(FIELD_OFFSET(DHSCO_BIND_TARGET, Flags) == 40);
C_ASSERT(FIELD_OFFSET(DHSCO_BIND_TARGET, Reserved) == 44);
#endif
