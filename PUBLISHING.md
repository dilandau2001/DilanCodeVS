# Publishing to the Visual Studio Marketplace

Steps to publish Dilan Code so it can be installed from Extensions > Manage Extensions.

## Once

1. **Publisher**: sign in at <https://marketplace.visualstudio.com/manage> with a Microsoft account and create a publisher. Its ID must be the `publisher` of `marketplace/publishManifest.json` (now `dilandau`); the `Publisher` of `src/DilanCodeVS/source.extension.vsixmanifest` (`Dilandau`) is the name shown in Visual Studio. The display name of the publisher is what users see.
2. **Optional, verified publisher**: in the publisher settings, verify a domain you own. It adds the verified badge and costs nothing.
3. **Personal access token**: in Azure DevOps (<https://dev.azure.com>, any organisation) create a token with the scope *Marketplace > Manage* and "All accessible organizations". Keep it out of the repository.

## Each version

1. Raise `Version` in `source.extension.vsixmanifest` and add the changes to `CHANGELOG.md`.
2. Build: `.\build.ps1` (Release). Delete `bin` and `obj` first when the version changes.
3. Publish with `VsixPublisher.exe`, which comes with the Visual Studio SDK workload (`VSSDK\VisualStudioIntegration\Tools\Bin` in the Visual Studio folder):

   ```powershell
   & "<Visual Studio>\VSSDK\VisualStudioIntegration\Tools\Bin\VsixPublisher.exe" publish `
       -payload src\DilanCodeVS\bin\Release\net472\DilanCodeVS.vsix `
       -publishManifest marketplace\publishManifest.json `
       -personalAccessToken $env:VS_MARKETPLACE_TOKEN
   ```

   Or upload the `.vsix` by hand in <https://marketplace.visualstudio.com/manage> and paste `marketplace/overview.md` as the description.

The Marketplace checks the package before listing it; it can take some minutes. Users get updates automatically.

## Before the first publication

- **License**: MIT (`LICENSE.txt`, included in the VSIX).
- **Identity**: the VSIX `Identity Id` is `DilanCode.VisualStudio`. Once published it cannot change.
- **Screenshots**: replace the `PreviewImage` (now the icon) with a screenshot of the chat, and add images to the overview if they are hosted somewhere public.
- **Links**: `<MoreInfo>`, the About window and the overview can point to the source repository only if it is public; otherwise use the Marketplace Q&A.
- **Trademarks**: the name and icon are Dilan's own. "Claude" appears only to say that the extension works with Claude and Claude Code; do not use Anthropic logos.
