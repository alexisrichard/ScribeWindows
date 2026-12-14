# Verify a Windows package

Check the ZIP before extraction. Use the expected tag, full source commit and SHA-256
from the reviewed release. A checksum identifies the exact file. Signed provenance
also binds the file to the build workflow, repository and source commit.

## Download checks

In PowerShell, set `$zip` to the downloaded file path and `$sha256` to the 64 hex digits
of the published ZIP digest. The installer checks a separate digest for each of its
own downloads, including previously cached models.

```powershell
if ($sha256 -notmatch '\A[0-9a-f]{64}\z' -or
    (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $sha256) {
    throw 'Package checksum check failed.'
}
```

For a release with signed provenance, set `$tag` to its version tag and `$commit` to
the expected 40-character commit ID from the reviewed source. Run the following with
the GitHub CLI before extraction. Stop if a required check fails.

```powershell
if ($commit -notmatch '\A[0-9a-f]{40}\z' -or $tag -notmatch '^v[0-9]') { throw 'Check the release inputs.' }
gh attestation verify $zip --repo alexisrichard/ScribeWindows `
    --signer-workflow alexisrichard/ScribeWindows/.github/workflows/ci.yml `
    --source-ref "refs/tags/$tag" --source-digest $commit
if ($LASTEXITCODE -ne 0) { throw 'Package provenance check failed.' }
```

Older ZIPs may have a checksum only. They do not gain provenance retroactively.
GitHub signs the provenance statement. This does not add an Authenticode signature
to the executable.

## Build a release candidate

1. Review the intended commit and version tag. Confirm that the tag resolves to that commit.
2. Run `gh workflow run ci.yml --repo alexisrichard/ScribeWindows --ref "$tag"`.
   The Windows jobs build, test the installer and transcribe synthetic speech. They
   upload the tested ZIP on success for seven days. They never upload job folders.
3. Check that the release job passed. It downloads that same ZIP and verifies the signed
   statement against the workflow, tag and commit. Only a manual run on a version tag
   in this repository grants the attestation job signing permissions.
4. Extract the ZIP from the workflow artifact wrapper. Verify it as above, record its
   digest and distribute those exact bytes with the reviewed commit ID. Publishing
   a release remains a separate action.

Pin action updates to reviewed full commit IDs. See GitHub's
[secure use guidance](https://docs.github.com/en/actions/reference/security/secure-use)
and [artifact attestation guide](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations).
