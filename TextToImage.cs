// TextToImage.cs: paste a Hugging Face model link, type prompts, get images.
// Only needs the .NET 10 SDK. Everything else is installed automatically
// into this folder on the first run (several GB).
// Run:  dotnet run TextToImage.cs

#:property PublishAot=false

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;

// ====================  SETTINGS: edit these, save, run again  ====================
var userSettings = new Dictionary<string, string>
{
    ["WIDTH"]         = "512",     // pixels, e.g. "512" or "1024". "0" = the model's usual size
    ["HEIGHT"]        = "512",     // pixels. "0" = the model's usual size
    ["STEPS"]         = "0",     // more = slower, often more detail. "0" = the model's usual
    ["GUIDANCE"]      = "-1",    // how strictly to follow the prompt. "-1" = the model's usual
    ["SEED"]          = "-1",    // "-1" = random. Any other number repeats a picture
    ["IMAGES"]        = "1",     // pictures to make for each prompt
    ["LORA_STRENGTH"] = "1.0",   // how strong an add-on is, e.g. "0.7"
    ["COMPRESSION"]   = "auto",  // "auto" = shrink big MOSS models on small cards, "off" = never
    ["OUTPUT_FOLDER"] = "outputs",
};
// =================================================================================

try
{
    Console.Write("Hugging Face model link: ");
    string input = Console.ReadLine()?.Trim() ?? "";

    // Accepts https://huggingface.co/owner/name[/blob/main/file.safetensors] or owner/name
    bool isUrl = input.Contains("://");
    var uri = isUrl ? new Uri(input) : null;
    string[] parts = (uri?.AbsolutePath ?? input).Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length < 2 || (uri != null && uri.Host != "huggingface.co"))
        throw new Exception("That doesn't look like a Hugging Face model link.");
    string repo = $"{parts[0]}/{parts[1]}";
    string file = parts.Length > 4 && parts[2] is "blob" or "resolve"
        ? Uri.UnescapeDataString(string.Join('/', parts[4..])) : "";

    string uv = await GetUv();
    bool windows = OperatingSystem.IsWindows();
    string python = Path.GetFullPath(windows ? @"env\Scripts\python.exe" : "env/bin/python");

    if (!File.Exists("env/.ready4"))
    {
        Console.WriteLine("First run: installing Python and the AI libraries...");
        if (!File.Exists(python)) Run(uv, "venv", "--python", "3.12", "env");
        // "auto" picks the PyTorch build that matches your graphics card.
        Run(uv, "pip", "install", "--python", python, "--torch-backend=auto", "--upgrade-package", "diffusers",
            "torch", "torchvision", "diffusers", "transformers", "accelerate",
            "peft", "safetensors", "sentencepiece", "protobuf", "huggingface_hub", "gguf", "bitsandbytes");

        // PyTorch on Windows also needs Microsoft's Visual C++ runtime.
        if (windows && Start(python, "-c", "import torch") != 0)
            Run("winget", "install", "-e", "--id", "Microsoft.VCRedist.2015+.x64");
        Run(python, "-c", "import torch");
        File.WriteAllText("env/.ready4", "");
    }

    File.WriteAllText("runner.py", PythonCode());
    foreach (var (name, value) in userSettings)
        Environment.SetEnvironmentVariable("TTI_" + name, value);
    // Keep downloaded models in this folder.
    Environment.SetEnvironmentVariable("HF_HOME", Path.GetFullPath("models"));
    Run(python, "runner.py", repo, file);
    return 0;
}
catch (Exception ex)
{
    Console.WriteLine($"\nStopped: {ex.Message}");
    return 1;
}

// Downloads uv (a small Python installer) into ./tools if it isn't there yet.
static async Task<string> GetUv()
{
    bool windows = OperatingSystem.IsWindows();
    string exe = windows ? "uv.exe" : "uv";
    if (Directory.Exists("tools") &&
        Directory.GetFiles("tools", exe, SearchOption.AllDirectories) is [var found, ..])
        return Path.GetFullPath(found);

    string cpu = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
    string asset = windows ? $"uv-{cpu}-pc-windows-msvc.zip"
        : OperatingSystem.IsMacOS() ? $"uv-{cpu}-apple-darwin.tar.gz"
        : $"uv-{cpu}-unknown-linux-gnu.tar.gz";

    Console.WriteLine("Downloading the installer (uv)...");
    Directory.CreateDirectory("tools");
    using var http = new HttpClient();
    using var data = new MemoryStream(await http.GetByteArrayAsync(
        $"https://github.com/astral-sh/uv/releases/latest/download/{asset}"));
    if (windows)
        ZipFile.ExtractToDirectory(data, "tools", overwriteFiles: true);
    else
    {
        using var gzip = new GZipStream(data, CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gzip, "tools", overwriteFiles: true);
    }
    return Path.GetFullPath(Directory.GetFiles("tools", exe, SearchOption.AllDirectories)[0]);
}

static int Start(string program, params string[] args)
{
    using var process = Process.Start(new ProcessStartInfo(program, args))!;
    process.WaitForExit();
    return process.ExitCode;
}

static void Run(string program, params string[] args)
{
    int code = Start(program, args);
    if (code != 0)
        throw new Exception($"{Path.GetFileName(program)} failed (code {code}). See the messages above.");
}

// The image models are Python libraries, so this part is written out as runner.py.
static string PythonCode() => """"
import json, os, struct, sys, time
# Stop downloaded speed-up kernels from loading: some need Linux-only "triton".
os.environ["USE_HUB_KERNELS"] = "NO"
import torch
import diffusers
import huggingface_hub
from diffusers import DiffusionPipeline, StableDiffusionPipeline, StableDiffusionXLPipeline
from huggingface_hub import hf_hub_download, model_info

if torch.cuda.is_available():
    device = "cuda"
    dtype = torch.bfloat16 if torch.cuda.is_bf16_supported() else torch.float16
elif torch.backends.mps.is_available():
    device, dtype = "mps", torch.float16
else:
    device, dtype = "cpu", torch.float32
    print("No supported graphics card found. Using the processor, which is VERY slow.")


settings = {}  # extra generation settings some models need
addon = False  # becomes True when loading a LoRA
compress_image_model = False
GB = 2 ** 30


def option(name):
    return os.environ["TTI_" + name].strip()


def compress(model, keep=()):
    # Shrinks the big layers to 4-bit, one at a time, after the add-on is blended in.
    import bitsandbytes as bnb
    for name, layer in list(model.named_modules()):
        # Small input and output layers stay at full precision.
        # MOSS reads the number type of some layers, so those must stay uncompressed.
        if (type(layer) is not torch.nn.Linear or name.endswith((".q", ".proj"))
                or any(word in name for word in ("embed", "final", "proj_out", "modulation", *keep))):
            continue
        parent, _, child = name.rpartition(".")
        small = bnb.nn.Linear4bit(layer.in_features, layer.out_features,
                                  bias=layer.bias is not None,
                                  compute_dtype=dtype, quant_type="nf4")
        small.weight = bnb.nn.Params4bit(layer.weight.data, requires_grad=False, quant_type="nf4")
        if layer.bias is not None:
            small.bias = torch.nn.Parameter(layer.bias.data, requires_grad=False)
        setattr(model.get_submodule(parent), child, small.to("cuda"))


def place(pipe):
    # Keeping everything on the graphics card avoids reloading it for every prompt.
    if device != "cuda":
        pipe.to(device)
        return
    parts = [p for p in pipe.components.values() if isinstance(p, torch.nn.Module)]
    waiting = sum(t.numel() * t.element_size() for p in parts
                  for t in p.parameters() if t.device.type != "cuda")
    torch.cuda.empty_cache()
    free, total = torch.cuda.mem_get_info()
    print(f"Graphics card: {torch.cuda.get_device_name(0)}, "
          f"{total / GB:.0f} GB ({free / GB:.1f} GB free). "
          f"Still to load onto it: {waiting / GB:.1f} GB")
    if waiting + 3 * GB >= free and hasattr(getattr(pipe, "vae", None), "enable_tiling"):
        pipe.vae.enable_tiling()  # builds the picture in pieces, using less memory
    if waiting + 1 * GB < free:  # leave room to work in
        for p in parts:
            if not getattr(p, "is_quantized", False):
                p.to("cuda")
        print("Model stays on the graphics card (fastest).")
    else:
        pipe.enable_model_cpu_offload()
        print("Model doesn't fit all at once, so parts are swapped in for each prompt.")


def time_stages(pipe):
    # Prints how long each stage takes, to show where the waiting happens.
    seen = set()
    def watch(part, label):
        if isinstance(part, torch.nn.Module):
            def done(*_):
                if label not in seen:
                    seen.add(label)
                    print(f"\n[{time.time() - started[0]:.1f}s] {label}")
            part.register_forward_hook(done)
    started = [0.0]
    watch(getattr(pipe, "text_encoder", None), "prompt has been read")
    watch(getattr(pipe, "transformer", None) or getattr(pipe, "unet", None), "first step finished")
    def start():
        seen.clear()
        started[0] = time.time()
    return start


def choose(names):
    if not names:
        sys.exit("No .safetensors or .gguf model found in that repo, so it isn't supported.")
    if len(names) == 1:
        return names[0]
    for number, name in enumerate(names, 1):
        print(f"  {number}. {name}")
    return names[int(input("Which file number? ")) - 1]


def read_header(path):
    # Returns every weight's name and shape without loading the whole file.
    if path.endswith(".gguf"):
        from gguf import GGUFReader
        return {t.name: [int(n) for n in t.shape] for t in GGUFReader(path).tensors}
    with open(path, "rb") as f:
        header = json.loads(f.read(struct.unpack("<Q", f.read(8))[0]))
    return {k: v["shape"] for k, v in header.items() if k != "__metadata__"}


def is_lora_file(keys):
    return any(mark in k for k in keys for mark in ("lora_A.", "lora_down.", "lora_unet_"))


def identify(shapes):
    # Newer families: (model class, usual base model), judged by the weight names.
    names = {k.removeprefix("model.diffusion_model."): v for k, v in shapes.items()}

    def has(text):
        return any(k.startswith(text) for k in names)

    if has("txtfusion.projector."):
        return "Krea2Transformer2DModel", "krea/Krea-2-Turbo"
    if has("double_stream_modulation_img"):
        width = max(names.get("img_in.weight", [0]))
        base = {3072: "FLUX.2-klein-4B", 4096: "FLUX.2-klein-9B", 6144: "FLUX.2-dev"}.get(width)
        if base:
            return "Flux2Transformer2DModel", "black-forest-labs/" + base
    elif has("double_blocks.") and not has("distilled_guidance_layer"):
        version = "dev" if has("guidance_in") else "schnell"
        return "FluxTransformer2DModel", "black-forest-labs/FLUX.1-" + version
    elif has("joint_blocks."):
        size = "large" if has("joint_blocks.37.") else "medium"
        return "SD3Transformer2DModel", "stabilityai/stable-diffusion-3.5-" + size
    elif has("cap_embedder.") and has("noise_refiner."):
        return "ZImageTransformer2DModel", "Tongyi-MAI/Z-Image-Turbo"
    elif has("transformer_blocks.0.img_mod") and has("txt_norm."):
        return "QwenImageTransformer2DModel", "Qwen/Qwen-Image"
    return None


def read_scaled(path):
    # ComfyUI "FP8" files store small numbers plus a multiplier. Undo that here.
    from safetensors.torch import load_file
    state = load_file(path)
    for key in [k for k in state if k.endswith(".comfy_quant")]:
        kind = json.loads(bytes(state.pop(key).tolist())).get("format", "")
        if not kind.startswith("float8"):
            sys.exit(f"This file uses '{kind}' compression, which isn't supported.")
    for key in [k for k in state if k.endswith((".scale_weight", ".weight_scale"))]:
        target = key.rsplit(".", 1)[0] + ".weight"
        state[target] = state[target].to(dtype) * state.pop(key).to(dtype)
    for key in [k for k in state if k.endswith("scaled_fp8") or k.endswith(".input_scale")]:
        del state[key]
    return state


def load_krea(path, base):
    model_options = {"torch_dtype": dtype, "config": base, "subfolder": "transformer"}
    base_options = {"torch_dtype": dtype}
    small = (device == "cuda" and option("COMPRESSION") != "off"
             and torch.cuda.get_device_properties(0).total_memory < 30 * GB)
    if path.endswith(".gguf"):
        model_options["quantization_config"] = diffusers.GGUFQuantizationConfig(compute_dtype=dtype)
    if small:
        print("Using compressed (4-bit) mode to fit your graphics card.")
        base_options["quantization_config"] = diffusers.PipelineQuantizationConfig(
            quant_backend="bitsandbytes_4bit",
            quant_kwargs={"load_in_4bit": True, "bnb_4bit_quant_type": "nf4",
                          "bnb_4bit_compute_dtype": dtype},
            components_to_quantize=["text_encoder"])
    print(f"Detected a Krea 2 model. Also getting parts from {base}...")
    weights = path if path.endswith(".gguf") else read_scaled(path)
    transformer = diffusers.Krea2Transformer2DModel.from_single_file(weights, **model_options)
    del weights
    if small and not path.endswith(".gguf"):
        # The library can't compress a single file while loading it, so do it afterwards.
        print("Compressing the image model (4-bit)...")
        compress(transformer, keep=("img_in",))
    pipe = DiffusionPipeline.from_pretrained(base, transformer=transformer, **base_options)
    if "Turbo" in base:
        settings.update(num_inference_steps=8, guidance_scale=0.0)
    else:
        settings.update(num_inference_steps=28, guidance_scale=4.5)
    return pipe


def single_file(path, tagged_bases):
    shapes = read_header(path)
    gguf = path.endswith(".gguf")

    if any(k.startswith("model.diffusion_model.input_blocks") for k in shapes) and not gguf:
        is_xl = any(k.startswith("conditioner.embedders.1") for k in shapes)
        kind = StableDiffusionXLPipeline if is_xl else StableDiffusionPipeline
        return kind.from_single_file(path, torch_dtype=dtype)

    found = identify(shapes)
    if not found:
        print("Some of the names inside this file:", list(shapes)[:5])
        sys.exit("This file's model type isn't supported.")
    class_name, base = found
    # Use the base named on the model's page if it is an official one from the same maker.
    for tagged in tagged_bases:
        if tagged.split("/")[0] == base.split("/")[0]:
            base = tagged

    if class_name == "Krea2Transformer2DModel":
        # "Raw" is the slow base version; most shared mixes are built on "Turbo".
        if "raw" in os.path.basename(path).lower():
            base = "krea/Krea-2-Raw"
        return load_krea(path, base)

    options = {"torch_dtype": dtype, "config": base, "subfolder": "transformer"}
    if gguf:
        options["quantization_config"] = diffusers.GGUFQuantizationConfig(compute_dtype=dtype)
    print(f"Detected a {class_name.split('Transformer')[0]} model. Also getting parts from {base}...")
    transformer = getattr(diffusers, class_name).from_single_file(path, **options)
    pipe = DiffusionPipeline.from_pretrained(base, transformer=transformer, torch_dtype=dtype)

    # Fast ("distilled") models need only a few steps.
    if "schnell" in base:
        settings.update(num_inference_steps=4, guidance_scale=0.0)
    elif "Turbo" in base:
        settings.update(num_inference_steps=9, guidance_scale=0.0)
    elif "klein" in base and "base" not in base:
        settings.update(num_inference_steps=4, guidance_scale=1.0)
    return pipe


def moss_image(repo):
    # MOSS-Image ships its own code with the model. Running downloaded code is
    # only allowed here for its official publisher.
    if not repo.startswith("OpenMOSS-Team/"):
        sys.exit("Only the official OpenMOSS-Team MOSS-Image models are supported.")
    extra = {}
    if device == "cuda" and torch.cuda.get_device_properties(0).total_memory < 23 * GB and option("COMPRESSION") != "off":
        # Shrink to 4-bit so it fits on the card. An add-on can only be blended
        # into a full-size image model, so then only the text reader is shrunk.
        global compress_image_model
        compress_image_model = True
        parts = ["text_encoder"]
        print("Using compressed (4-bit) mode for:", ", ".join(parts))
        extra["quantization_config"] = diffusers.PipelineQuantizationConfig(
            quant_backend="bitsandbytes_4bit",
            quant_kwargs={"load_in_4bit": True, "bnb_4bit_quant_type": "nf4",
                          "bnb_4bit_compute_dtype": dtype},
            components_to_quantize=parts)
    pipe = DiffusionPipeline.from_pretrained(
        repo, custom_pipeline="pipeline_moss_image", trust_remote_code=True,
        torch_dtype={"default": dtype, "vae": torch.float32}, **extra)
    pipe.scheduler = type(pipe.scheduler).from_config(pipe.scheduler.config)
    settings.update(height=1024, width=1024, num_inference_steps=30,
                    guidance_scale=3.0, uncond_skip_layers=[22])
    if compress_image_model and not addon:
        print("Compressing the image model (4-bit)...")
        compress(pipe.transformer)
    return pipe


def full_repo(repo, files):
    with open(hf_hub_download(repo, "model_index.json"), encoding="utf-8") as f:
        if json.load(f).get("_class_name") == "MOSSImagePipeline":
            return moss_image(repo)
    # Some repos only ship the smaller "fp16" files.
    if any(f.endswith(".fp16.safetensors") for f in files):
        try:
            return DiffusionPipeline.from_pretrained(
                repo, torch_dtype=dtype, variant="fp16", use_safetensors=True)
        except (OSError, ValueError):
            pass
    return DiffusionPipeline.from_pretrained(repo, torch_dtype=dtype, use_safetensors=True)


def add_lora(pipe, path):
    strength = float(option("LORA_STRENGTH"))
    if hasattr(pipe, "load_lora_weights"):
        pipe.load_lora_weights(path)
        if strength != 1.0:
            pipe.fuse_lora(lora_scale=strength)
        return
    # Some pipelines (such as MOSS-Image) can't load add-ons themselves,
    # so blend the add-on's weights into the model by hand.
    from safetensors.torch import load_file
    state = load_file(path)
    layers = {}
    for name, module in pipe.transformer.named_modules():
        if isinstance(module, torch.nn.Linear):
            layers[name] = module
            layers["lora_unet_" + name.replace(".", "_")] = module

    used = set()
    for key, down in state.items():
        for a, b in ((".lora_A.", ".lora_B."), (".lora_down.", ".lora_up.")):
            if a not in key:
                continue
            layer = name = key.split(a)[0]
            for prefix in ("base_model.model.", "diffusion_model.", "transformer."):
                layer = layer.removeprefix(prefix)
            up_key = key.replace(a, b)
            if layer not in layers or up_key not in state:
                continue
            weight = layers[layer].weight
            up = state[up_key]
            if up.shape[0] != weight.shape[0] or down.shape[1] != weight.shape[1]:
                continue
            alpha = state.get(name + ".alpha")
            scale = float(alpha) / down.shape[0] if alpha is not None else 1.0
            with torch.no_grad():
                weight += (up.float() @ down.float() * scale * strength).to(weight.dtype)
            used.update((key, up_key))

    total = sum(1 for k in state if not k.endswith(".alpha"))
    if not used:
        print("Some of the names inside the add-on:", list(state)[:5])
        sys.exit("This add-on doesn't match the model, so it can't be applied.")
    if len(used) < total:
        print(f"Warning: only {len(used)} of {total} add-on weights matched.")
    else:
        print("Add-on applied.")


def load(repo, file):
    info = model_info(repo)
    files = [s.rfilename for s in info.siblings]
    tags = info.tags or []
    bases = [t.split(":")[-1] for t in tags if t.startswith("base_model:")]

    if "model_index.json" in files and not file:
        return full_repo(repo, files)

    weights = [f for f in files if f.endswith((".safetensors", ".gguf"))]
    name = file or choose(weights)
    path = hf_hub_download(repo, name)

    if name.endswith(".safetensors") and ("lora" in tags or is_lora_file(read_header(path))):
        if bases:
            base = bases[0]
        else:
            link = input("This is an add-on (LoRA). Paste its base model's link: ").strip()
            base = "/".join(link.split("huggingface.co/")[-1].strip("/").split("/")[:2])
        print(f"This is an add-on for {base}. Getting that too...")
        global addon
        addon = True
        pipe = load(base, "")
        add_lora(pipe, path)
        if compress_image_model:
            print("Compressing the image model (4-bit)...")
            compress(pipe.transformer)
        return pipe

    return single_file(path, bases)


repo, file = sys.argv[1], sys.argv[2]
print("Loading the model (the first download can take a long time)...")
try:
    try:
        pipe = load(repo, file)
    except Exception as error:
        # Some models require you to sign in and accept their terms first.
        text = f"{error} {error.__cause__}".lower()
        if not any(word in text for word in
                   ("gated", "401", "403", "not a local folder and is not a valid model")):
            raise
        print("This model needs a Hugging Face login. On its page (and its base model's")
        print("page, if any), accept the terms, then make a free 'Read' access token.")
        token = input("Paste your token: ").strip()
        try:
            huggingface_hub.login(token)  # saved in models/token, so you're only asked once
        except Exception as problem:
            sys.exit(f"That token didn't work: {problem}")
        pipe = load(repo, file)
except Exception as error:
    sys.exit(f"Couldn't load that model: {error}")

place(pipe)
start_timer = time_stages(pipe)

# Your settings override the model's usual values.
for key, name in (("width", "WIDTH"), ("height", "HEIGHT"), ("num_inference_steps", "STEPS")):
    if int(option(name)) > 0:
        settings[key] = int(option(name))
for key in ("width", "height"):
    if key in settings:
        settings[key] = max(16, settings[key] // 16 * 16)  # must be a multiple of 16
if float(option("GUIDANCE")) >= 0:
    settings["guidance_scale"] = float(option("GUIDANCE"))

# The phone app uses a temporary folder and empties it as pictures arrive.
folder = os.environ.get("DARKROOM_FOLDER") or option("OUTPUT_FOLDER") or "outputs"
os.makedirs(folder, exist_ok=True)
while True:
    prompt = input("\nPrompt (blank to quit): ").strip()
    if not prompt:
        break
    # The phone app sends the prompt and its settings together as JSON.
    request = {}
    if prompt.startswith("{"):
        try:
            request = json.loads(prompt)
            prompt = request["prompt"]
        except (ValueError, KeyError):
            request = {}
    extra = dict(settings)
    try:
        for key, name in (("width", "width"), ("height", "height"), ("num_inference_steps", "steps")):
            if request.get(name):
                extra[key] = int(request[name])
                if key != "num_inference_steps":
                    extra[key] = max(16, extra[key] // 16 * 16)
        if request.get("guidance"):
            extra["guidance_scale"] = float(request["guidance"])
        count = max(1, int(request.get("images") or option("IMAGES")))
        first_seed = int(request.get("seed") or option("SEED"))
        variance = min(10.0, max(0.0, float(request.get("variance") or 0)))
        request_id = int(request.get("id") or 0)
    except ValueError as error:
        print("Generation failed:", error)
        if request.get("id"):
            print("Finished", request["id"])
        continue

    class Cancelled(Exception):
        pass

    def check_cancel(*unused):
        # The server writes the newest request's number here. Newer than ours means stop.
        if not request_id:
            return
        try:
            with open(os.path.join(folder, "cancel")) as flag:
                newest = int(flag.read())
        except (OSError, ValueError):
            return
        if newest > request_id:
            raise Cancelled()

    if request_id:
        print("Started", request_id)
    for number in range(count):
        seed = time.time_ns() % 2**32 if first_seed < 0 else first_seed + number
        path = os.path.join(folder, f"image_{request_id}_{time.time_ns()}.png")
        hooks = []
        try:
            if variance > 0:
                # Add seeded noise to the prompt's word embeddings, so each picture reads it differently.
                noise_source = torch.Generator("cpu").manual_seed(seed)
                def jitter(module, inputs, output):
                    noise = torch.randn(output.shape, generator=noise_source).to(output.device)
                    spread = output.detach().float().std()
                    return (output.float() + noise * spread * variance * 0.05).to(output.dtype)
                for part in ("text_encoder", "text_encoder_2", "text_encoder_3"):
                    encoder = getattr(pipe, part, None)
                    if encoder is not None and hasattr(encoder, "get_input_embeddings"):
                        hooks.append(encoder.get_input_embeddings().register_forward_hook(jitter))
                if not hooks:
                    print("Variance isn't supported by this model.")
            # Checked before every model step, so a new request interrupts right away.
            for part in ("transformer", "transformer_2", "unet"):
                model = getattr(pipe, part, None)
                if hasattr(model, "register_forward_pre_hook"):
                    hooks.append(model.register_forward_pre_hook(check_cancel))
            check_cancel()
            start_timer()
            image = pipe(prompt=prompt, generator=torch.Generator("cpu").manual_seed(seed),
                         **extra).images[0]
            check_cancel()
            # Rename when finished, so the phone never sees half a picture.
            image.save(path + ".tmp", format="PNG")
            os.replace(path + ".tmp", path)
            print(f"Saved (seed {seed}):", os.path.abspath(path))
        except Cancelled:
            print("Cancelled for a newer request.")
            if hasattr(pipe, "maybe_free_model_hooks"):
                pipe.maybe_free_model_hooks()
            break
        except Exception as error:
            print("Generation failed:", error)
        finally:
            for hook in hooks:
                hook.remove()
    if request_id:
        print("Finished", request_id)
"""";
