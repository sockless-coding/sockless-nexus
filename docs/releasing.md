# Releasing

Actions > Release > Run workflow, on `main`. It tests, builds, signs the agent and publishes everything together.

## The key that signs the agent

Agents update themselves, as root or SYSTEM, but only to a program signed with this key. The release workflow reads it from the secret `AGENT_SIGNING_KEY`, and puts the public half in the agent. Without the secret, no release is made.

Make it once, in Bash, with `gh` signed in:

```sh
openssl ecparam -name prime256v1 -genkey -noout -out agent-signing.pem
gh secret set AGENT_SIGNING_KEY < agent-signing.pem
```

Then move `agent-signing.pem` to a password manager, and delete the file. GitHub never shows it again.

- **Lost or replaced:** agents refuse everything signed with another key. Each one then needs one update by hand.
- **Leaked:** whoever has it, and can also publish a release here or take over a Nexus, can run anything on the machines with an agent. Replace it at once, and update all agents by hand.
