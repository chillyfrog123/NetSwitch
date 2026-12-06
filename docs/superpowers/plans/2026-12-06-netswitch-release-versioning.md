# NetSwitch release versioning

1. Verify the existing release tags, their source versions, and the ProductVersion inside each original MSI. Preserve published Git references and binary assets if those values agree.
2. Add a Windows Installer version check to the build. Use the same three-part version for source, the MSI and both installed executables. If GitHub is building a tag or the operator supplies -ReleaseTag, reject a mismatch before packaging.
3. Exercise matching, malformed, out-of-range and mismatched versions. Run the existing Windows tests and build the current package with a matching tag. Do not publish a second binary for an existing tag.
4. Explain the version gap in the current repository docs and publish the verified tooling changes to main.
