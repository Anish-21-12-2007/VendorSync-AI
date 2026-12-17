# VendorSync AI demo

[VendorSync AI repository](https://github.com/Anish-21-12-2007/VendorSync-AI)

Follow the [root setup guide](../README.md) for a fresh installation. Use the sample dossier and the normal Release command. The isolated benchmark is offline.

1. Wait for green Backend, Portals, Watcher and Test site indicators and the Hindsight Cloud label. [Health](http://localhost:8000/api/health) should show `live_cloud`.
2. On the demo dataset only, open **Memory & Rules → Reset demo to cold start**. This replaces active facts and rules. Keep private records off screen.
3. Open **Autopilot → Run all three**. Use **Use hint** for each sample question. Show the NovaTech GSTIN rejection and retry, then Vertex. Repeat without resetting to show zero questions.
4. In **Audit & Receipts** show a confirmation. Open the [live inspector](http://localhost:3010/inspector) and clear test submissions if desired. This leaves learning and receipts intact.
5. Reset demo memory before each separate cold scenario. Run **Test KYC** twice, then reset and run **Test procurement** twice. Show the uploaded filenames, rejection and accepted codes in the inspector.
6. Keep keys, provider settings and private files out of the recording. The sample flows use deterministic mapping with live Hindsight. ChatGPT is optional for Assistant tasks.
