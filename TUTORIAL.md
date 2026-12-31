# Your first conversation with LLM Assistant

If **LLM Assistant** already shows a model, [start a chat](#3-start-a-chat). Otherwise, install the extension and connect one language model. Your image-generation backend alone does not provide a chat model.

These steps refer to the computer running SwarmUI. On a shared installation, ask the server administrator to install the extension and set up a backend.

## 1. Install the extension

1. Start with a working [SwarmUI installation](https://github.com/mcmonkeyprojects/SwarmUI) and Git. Open a terminal in the SwarmUI folder that contains `src` and the update scripts.
2. If the extension is missing, run the command below. If you already have a copy, update that copy instead.

   ```sh
   git clone https://github.com/HartsyAI/SwarmUI-LLMAssistant.git src/Extensions/SwarmUI-LLMAssistant
   ```

3. Run `update-windows.bat` on Windows or `./update-linuxmac.sh` on Linux or macOS from the SwarmUI folder. Restart SwarmUI and reload the browser. Look for the **LLM Assistant** tab.

## 2. Connect one backend

Open **Server > Backends**. Pick one option under **Add new backend of type** and confirm. Skip this step if an administrator has already connected a model.

### Run a GGUF model on the SwarmUI server

1. Choose an instruct or chat model supported by the [local engine](README.md#local-engine-settings). Start small enough to fit the server's available memory. Check the model license before downloading.
2. Put the actual `.gguf` file in `Models/llm/` under the SwarmUI folder, or use a configured LLM model folder. Refresh the model list.
3. Add **LLM: Local (HartsyInference GGUF)**. Start with **Device** and **VRAM Mode** on **Auto**. Save any changes and check that the backend is running. The first message may take a while to load the model.

### Connect to an API

1. Start the service or get access to a hosted provider. Hosted providers may charge for requests and receive your messages, instructions and attachments.
2. Add **LLM: Remote (OpenAI-Compatible)**. Set **Address** to the service address. For example, use `http://localhost:11434` for Ollama running on the SwarmUI server or `http://localhost:1234` for LM Studio with its server enabled. Here `localhost` means the machine running SwarmUI.
3. For OpenAI or Anthropic, save your own provider key under **User > API Keys**. Leave the shared **Authorization Header** empty when using personal keys. See [remote settings](README.md#remote-openai-compatible-settings) for other services.
4. Save the card. Choose **Default Model** or enter a model ID your provider supports, then save again. A running backend still needs a working model and any required credentials.

## 3. Start a chat

The screenshots use an isolated test server and scripted replies. Your models, assistants and available controls may differ.

1. Open **LLM Assistant**. If the guide says you need a backend, connect one and choose **Check again** under **Setup details**. If you see **Start your first chat**, you can type immediately or choose an example. You can edit the example before sending it. The starter set is optional.

   ![The first chat offers two editable prompts and optional setup details](Assets/screenshots/first-chat-setup.png)

2. Pick an assistant if a gallery appears. Choose a model in the model picker. Leave **Ask** selected while learning the tools. Select the status below the message box to check the model route and external tools. **Local API** can still forward messages to a hosted provider. Tool approvals are separate from sending chat messages to that service.
3. Try *I hand you a brass key with three notches. What does it open?* Select **Send** or press **Enter**. Use **Shift+Enter** for a new line. If you turned off **Enter to Send**, use **Ctrl+Enter** or **Cmd+Enter** to send.
4. In the same conversation ask *What are you holding?* The assistant can use earlier messages in this chat. You can return to it from the sidebar.

   ![A roleplay assistant recalls the brass key in the next reply](Assets/screenshots/first-chat-followup.png)

## 4. Try one feature at a time

- Use the sliders above the chat to change the temperature or reply limit for this conversation until the page reloads. Use the gear and **Chat defaults** to save preferences for future replies.
- Open **Instructions** to inspect the system prompt, estimated token costs and tool descriptions. To let the assistant offer fewer tools for a particular model, open **Settings > Context by model**, select that model and expand **Advanced model settings**. Enable **Smart Tool Selection** and choose **Save my overrides**. **Instructions** shows which tools were omitted.
- Use **Thinking** to see what the model supports. **Display** controls visibility of reasoning already returned by the model.
- Select **Tools** and search for *folder*. You can also type `/` in the message box. Choose **List Files** (`file_list`) to list your assistant folder. Leave the path empty for the top level. Code mode has its own workspace tools. Tool availability depends on the assistant and server. Review any proposed action before approving it.

  ![Searching for folder shows List Files, which browses the assistant folder](Assets/screenshots/first-chat-tools.png)

- Open **Settings > Assistants** to create a character or change its instructions. For a conversation that needs no tools, turn tools off for that assistant.
- Use the paperclip to attach a [document](README.md#documents) or an [image](README.md#vision). Image understanding requires a compatible model.

## If something goes wrong

| Symptom | First check |
| --- | --- |
| Missing tab | Confirm the extension is directly under `src/Extensions` and check the SwarmUI logs. On a shared server, ask the administrator to check your role’s permission to view the LLM Assistant tab. |
| Empty model picker | Check backend status, refresh the list and verify the GGUF folder or provider address on the server. |
| Authentication failed | Check the provider, personal API key and account access. |
| Model fails to load | Try a smaller model and check available memory. If an existing chat runs out of context, try compacting it or start a new chat. |

See [troubleshooting](README.md#troubleshooting) and the [settings reference](README.md#settings-reference) for more detail.
