# Publishing to the Visual Studio Marketplace

Steps to publish Dilan Code so it can be installed from Extensions > Manage Extensions.

## Once

1. **Publisher**: sign in at <https://marketplace.visualstudio.com/manage> with a Microsoft account and create a publisher. Its ID must be the `publisher` of `marketplace/publishManifest.json` (`dilandau2001`); the `Publisher` of `src/DilanCodeVS/source.extension.vsixmanifest` (`Dilandau`) is the name shown in Visual Studio. The display name of the publisher is what users see.
2. **Optional, verified publisher**: in the publisher settings, verify a domain you own. It adds the verified badge and costs nothing.
3. **Credentials for the command line (optional)**: since December 1, 2026 Azure DevOps no longer creates global personal access tokens ("All accessible organizations"), which `VsixPublisher.exe` used. Publish by uploading the `.vsix` in the web page (below). For automation, the Marketplace now offers *Trusted Publishing* (a managed identity added to the publisher); `publish.ps1` only works if you still have a valid token with the *Marketplace > Manage* scope.

## Each version

1. Raise `Version` in `source.extension.vsixmanifest` and add the changes to `CHANGELOG.md`.
2. Build: `.\build.ps1` (Release). Delete `bin` and `obj` first when the version changes. The package to publish is `dist\DilanCodeVS-<version>.vsix` (the build copies it there): upload that one, not `bin\...\DilanCodeVS.vsix`, which has no version in its name, and check that the upload form shows the new version.
3. Publish:

   ```powershell
   $env:VS_MARKETPLACE_TOKEN = '<token>'   # only in this console, never in a file
   .\publish.ps1
   ```

   `publish.ps1` uses `VsixPublisher.exe` from the `Microsoft.VSSDK.BuildTools` NuGet package that the build restores (or from the Visual Studio SDK workload).

   Or, the usual way now, upload `dist\DilanCodeVS-<version>.vsix` in <https://marketplace.visualstudio.com/manage>: for a new extension **New extension > Visual Studio**; for a new version, **... > Manage** on the extension, then **Add version** at the end of the page. Paste `marketplace/overview.md` as the description.

The Marketplace checks the package before listing it; it can take some minutes. Users get updates automatically.

## Before the first publication

Done in the repository:

- **Preview**: `<Preview>true</Preview>` in the VSIX manifest (the Marketplace shows the Preview badge from it); the overview starts with a Preview note.
- **Categories**: coding, testing, build (valid Marketplace categories, at most 3).
- **Privacy**: [PRIVACY.md](PRIVACY.md), linked from the overview and the README and included in the VSIX.
- **Licenses**: MIT (`LICENSE.txt`) and [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) (Whisper.net, whisper.cpp, .NET libraries, WebView2 loader), both in the VSIX.
- **Links**: `<MoreInfo>`, `<GettingStartedGuide>`, the `repo` of `publishManifest.json`, the About window and the overview point to <https://github.com/dilandau2001/DilanCodeVS>.
- **Identity**: the VSIX `Identity Id` is `DilanCode.VisualStudio`. Once published it cannot change.
- **Trademarks**: the name and icon are Dilan's own. "Claude" appears only to say that the extension works with Claude and Claude Code, with the "not affiliated with Anthropic" notice; do not use Anthropic logos.
- **Safe defaults**: new conversations start in the `default` permission mode (the agent asks before edits, commands and web requests); `bypassPermissions` is off unless allowed in the settings.

Left to you:

1. **Make the repository public** (GitHub > Settings > General > Danger Zone > Change visibility), or every link above is a 404. Check first that the history has no secrets.
2. **Test in Visual Studio** the built-in agent from the panel, Light bulb > Dilan, and Fix/Explain with Dilan on a squiggle.
3. **Optional, screenshots**: replace the `PreviewImage` (now the icon) with a screenshot of the chat, and add images to the overview with absolute `raw.githubusercontent.com` URLs once the repository is public.
4. Create the publisher and token (see "Once") and publish (see "Each version").
