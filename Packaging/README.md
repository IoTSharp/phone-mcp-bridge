# Local telephone identity package

The Windows telephone transport APIs declare the restricted
`phoneLineTransportManagement` capability; dialing also uses `phoneCall`.
This folder prepares a Windows package identity for the existing WinForms
executable. It does not install certificates or packages and does not make calls.

1. Merge `app.identity.fragment.xml` into the existing application manifest and
   build the bridge for `net10.0-windows10.0.22621.0`.
2. Run `Prepare-IdentityPackage.ps1`. It copies this package manifest and generates
   local icon assets under the ignored private output directory.
   `-CreateUnsignedPackage` additionally runs MakeAppx with `/nv`, as used for
   external-location packages, to create an unsigned package. This skips
   MakeAppx semantic validation and does not prove deployment will succeed.
3. From Windows PowerShell, register the returned manifest with the returned
   external directory. Developer mode must already be enabled:

   ```powershell
   Add-AppxPackage -Register '<ManifestPath>' -ExternalLocation '<ExternalLocation>'
   ```

4. Relaunch the bridge with the matching identity. Read
   `telephony_capability_diagnostics` for this process's actual identity and
   `telephony_status` for observed Windows transports and lines. The current
   `connect_phone` tool uses our direct RFCOMM/HFP control implementation; it
   does not register a Windows telephone transport. The separate Windows
   registration experiment has not yet exposed a dialable line or audio route.

Package registration alone is not evidence that Windows granted a restricted
capability or that the iPhone exposed a usable line. Preserve the actual
`RequestAccessAsync`, registration, connection and line results. Store distribution
and restricted-capability approval are separate from this local developer setup.

Microsoft references: “Grant package identity by packaging with external location”
and `PhoneLineTransportDevice.RegisterApp` in Microsoft Learn.
