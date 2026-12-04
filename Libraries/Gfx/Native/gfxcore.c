/* gfxcore - TEMPORARY C core of gfx (2026-11-29), see gfxcore.h. Written from the gfx specs, not from the old C code.
   One Vulkan instance and device; per window a surface, a swapchain and two frames in flight; one sprite pipeline with premultiplied
   alpha blending; textures in device memory with a descriptor set each; the quads of a frame go into a host-visible vertex buffer and
   consecutive quads with the same texture are one draw. */
#include <vulkan/vulkan.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "gfxcore.h"
#include "sprite_vert.h"
#include "sprite_frag.h"
#define STB_TRUETYPE_IMPLEMENTATION
#define STBTT_STATIC
#include "stb_truetype.h"   /* v1.28, public domain or MIT (https://github.com/nothings/stb): the fonts of 2.7 */

/* the few GLFW functions the core needs (glfw3.h is not required: the declarations are written here) */
typedef struct GLFWwindow GLFWwindow;
extern const char** glfwGetRequiredInstanceExtensions(uint32_t* count);
extern VkResult glfwCreateWindowSurface(VkInstance instance, GLFWwindow* window, const VkAllocationCallbacks* allocator, VkSurfaceKHR* surface);
extern void glfwGetFramebufferSize(GLFWwindow* window, int* width, int* height);

#define MAX_WINDOWS 16
#define MAX_TEXTURES 4096
#define FRAMES 2
#define MAX_QUADS 16384
#define MAX_IMAGES 8

typedef struct { float x, y, u, v, r, g, b, a; } Vertex;

typedef struct {
  int used;
  GLFWwindow* glfw;
  VkSurfaceKHR surface;
  VkSwapchainKHR swapchain;
  VkExtent2D extent;
  uint32_t imageCount;
  VkImage images[MAX_IMAGES];
  VkImageView views[MAX_IMAGES];
  VkFramebuffer framebuffers[MAX_IMAGES];
  VkSemaphore renderDone[MAX_IMAGES];
  VkCommandBuffer cmd[FRAMES];
  VkSemaphore imageReady[FRAMES];
  VkFence inFlight[FRAMES];
  VkBuffer vbuf[FRAMES];
  VkDeviceMemory vmem[FRAMES];
  Vertex* vmap[FRAMES];
  uint32_t frame;          /* which of the frames in flight */
  uint32_t image;          /* the swapchain image of the current frame */
  int recording;
  uint32_t quadCount;      /* quads written in the current frame */
  uint32_t batchStart;     /* first quad of the pending draw */
  int32_t batchTexture;
} Window;

typedef struct {
  int used;
  VkImage image;
  VkDeviceMemory memory;
  VkImageView view;
  VkSampler sampler;
  VkDescriptorSet set;
} Texture;

static struct {
  int ready;
  VkInstance instance;
  VkPhysicalDevice gpu;
  VkDevice device;
  uint32_t queueFamily;
  VkQueue queue;
  VkCommandPool pool;
  VkDescriptorPool descriptorPool;
  VkDescriptorSetLayout setLayout;
  VkPipelineLayout pipelineLayout;
  VkRenderPass renderPass;
  VkPipeline pipeline;
  VkFormat format;
  VkColorSpaceKHR colorSpace;
  Window windows[MAX_WINDOWS];
  Texture textures[MAX_TEXTURES];
} G;

static char lastError[512] = "";

/* GFXC_TRACE=1: each step on stderr (for the checks) */
static int traceOn = -1;
#define TRACE(...) do { if (traceOn < 0) { const char* t = getenv("GFXC_TRACE"); traceOn = t != NULL && t[0] == '1'; } if (traceOn) { fprintf(stderr, "gfxcore: " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } } while (0)

static int32_t fail(const char* what, VkResult r) {
  snprintf(lastError, sizeof lastError, "%s (VkResult %d)", what, (int)r);
  TRACE("error: %s", lastError);
  return -1;
}

GFXC_API const char* gfxc_last_error(void) { return lastError; }

/* ---------------------------------------------------------------- memory */

static int32_t memoryType(uint32_t bits, VkMemoryPropertyFlags wanted) {
  VkPhysicalDeviceMemoryProperties props;
  vkGetPhysicalDeviceMemoryProperties(G.gpu, &props);
  for (uint32_t i = 0; i < props.memoryTypeCount; i++) {
    if ((bits & (1u << i)) && (props.memoryTypes[i].propertyFlags & wanted) == wanted) {
      return (int32_t)i;
    }
  }
  return -1;
}

static int32_t makeBuffer(VkDeviceSize size, VkBufferUsageFlags usage, VkMemoryPropertyFlags props, VkBuffer* buffer, VkDeviceMemory* memory) {
  VkBufferCreateInfo info = { VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO };
  info.size = size;
  info.usage = usage;
  info.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
  VkResult r = vkCreateBuffer(G.device, &info, NULL, buffer);
  if (r != VK_SUCCESS) return fail("vkCreateBuffer", r);
  VkMemoryRequirements req;
  vkGetBufferMemoryRequirements(G.device, *buffer, &req);
  int32_t type = memoryType(req.memoryTypeBits, props);
  if (type < 0) return fail("no memory type for a buffer", VK_ERROR_OUT_OF_DEVICE_MEMORY);
  VkMemoryAllocateInfo alloc = { VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
  alloc.allocationSize = req.size;
  alloc.memoryTypeIndex = (uint32_t)type;
  r = vkAllocateMemory(G.device, &alloc, NULL, memory);
  if (r != VK_SUCCESS) return fail("vkAllocateMemory", r);
  vkBindBufferMemory(G.device, *buffer, *memory, 0);
  return 0;
}

/* a command buffer for a one-time job (the upload of a texture), submitted and waited for */
static VkCommandBuffer beginOnce(void) {
  VkCommandBufferAllocateInfo info = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
  info.commandPool = G.pool;
  info.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
  info.commandBufferCount = 1;
  VkCommandBuffer cmd;
  vkAllocateCommandBuffers(G.device, &info, &cmd);
  VkCommandBufferBeginInfo begin = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
  begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
  vkBeginCommandBuffer(cmd, &begin);
  return cmd;
}

static void endOnce(VkCommandBuffer cmd) {
  vkEndCommandBuffer(cmd);
  VkSubmitInfo submit = { VK_STRUCTURE_TYPE_SUBMIT_INFO };
  submit.commandBufferCount = 1;
  submit.pCommandBuffers = &cmd;
  vkQueueSubmit(G.queue, 1, &submit, VK_NULL_HANDLE);
  vkQueueWaitIdle(G.queue);
  vkFreeCommandBuffers(G.device, G.pool, 1, &cmd);
}

/* ---------------------------------------------------------------- instance */

GFXC_API int32_t gfxc_init(void) {
  if (G.ready) return 0;
  uint32_t extCount = 0;
  const char** exts = glfwGetRequiredInstanceExtensions(&extCount);
  if (exts == NULL) return fail("GLFW gives no Vulkan instance extensions (is glfwInit called, is Vulkan available?)", VK_ERROR_EXTENSION_NOT_PRESENT);
  VkApplicationInfo app = { VK_STRUCTURE_TYPE_APPLICATION_INFO };
  app.pApplicationName = "Dflat gfx";
  app.pEngineName = "gfxcore";
  app.apiVersion = VK_API_VERSION_1_1;
  VkInstanceCreateInfo info = { VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO };
  info.pApplicationInfo = &app;
  info.enabledExtensionCount = extCount;
  info.ppEnabledExtensionNames = exts;
  const char* validation = "VK_LAYER_KHRONOS_validation";
  const char* wanted = getenv("GFXC_VALIDATION");
  if (wanted != NULL && wanted[0] == '1') {
    info.enabledLayerCount = 1;   /* GFXC_VALIDATION=1: the validation layer of the Vulkan SDK */
    info.ppEnabledLayerNames = &validation;
  }
  VkResult r = vkCreateInstance(&info, NULL, &G.instance);
  if (r != VK_SUCCESS) return fail("vkCreateInstance", r);
  G.ready = 1;
  TRACE("instance ready (%u extensions)", extCount);
  return 0;
}

/* the device is made with the first window: its queue must be able to present to a surface */
static int32_t makeDevice(VkSurfaceKHR surface) {
  uint32_t count = 0;
  vkEnumeratePhysicalDevices(G.instance, &count, NULL);
  if (count == 0) return fail("no Vulkan device", VK_ERROR_INITIALIZATION_FAILED);
  VkPhysicalDevice gpus[16];
  if (count > 16) count = 16;
  vkEnumeratePhysicalDevices(G.instance, &count, gpus);
  int best = -1, bestScore = -1;
  uint32_t bestFamily = 0;
  for (uint32_t i = 0; i < count; i++) {
    uint32_t famCount = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(gpus[i], &famCount, NULL);
    VkQueueFamilyProperties fams[32];
    if (famCount > 32) famCount = 32;
    vkGetPhysicalDeviceQueueFamilyProperties(gpus[i], &famCount, fams);
    for (uint32_t f = 0; f < famCount; f++) {
      VkBool32 present = VK_FALSE;
      vkGetPhysicalDeviceSurfaceSupportKHR(gpus[i], f, surface, &present);
      if ((fams[f].queueFlags & VK_QUEUE_GRAPHICS_BIT) && present) {
        VkPhysicalDeviceProperties props;
        vkGetPhysicalDeviceProperties(gpus[i], &props);
        int score = props.deviceType == VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU ? 2 : 1;
        if (score > bestScore) { best = (int)i; bestScore = score; bestFamily = f; }
        break;
      }
    }
  }
  if (best < 0) return fail("no Vulkan device can draw and present to the window", VK_ERROR_INITIALIZATION_FAILED);
  G.gpu = gpus[best];
  G.queueFamily = bestFamily;
  float priority = 1.0f;
  VkDeviceQueueCreateInfo queue = { VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO };
  queue.queueFamilyIndex = G.queueFamily;
  queue.queueCount = 1;
  queue.pQueuePriorities = &priority;
  const char* swapchainExt = VK_KHR_SWAPCHAIN_EXTENSION_NAME;
  VkDeviceCreateInfo info = { VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO };
  info.queueCreateInfoCount = 1;
  info.pQueueCreateInfos = &queue;
  info.enabledExtensionCount = 1;
  info.ppEnabledExtensionNames = &swapchainExt;
  VkResult r = vkCreateDevice(G.gpu, &info, NULL, &G.device);
  if (r != VK_SUCCESS) return fail("vkCreateDevice", r);
  vkGetDeviceQueue(G.device, G.queueFamily, 0, &G.queue);

  VkCommandPoolCreateInfo pool = { VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO };
  pool.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
  pool.queueFamilyIndex = G.queueFamily;
  r = vkCreateCommandPool(G.device, &pool, NULL, &G.pool);
  if (r != VK_SUCCESS) return fail("vkCreateCommandPool", r);

  VkDescriptorPoolSize size = { VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, MAX_TEXTURES };
  VkDescriptorPoolCreateInfo dpool = { VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO };
  dpool.flags = VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT;
  dpool.maxSets = MAX_TEXTURES;
  dpool.poolSizeCount = 1;
  dpool.pPoolSizes = &size;
  r = vkCreateDescriptorPool(G.device, &dpool, NULL, &G.descriptorPool);
  if (r != VK_SUCCESS) return fail("vkCreateDescriptorPool", r);

  VkDescriptorSetLayoutBinding binding = { 0 };
  binding.binding = 0;
  binding.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
  binding.descriptorCount = 1;
  binding.stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT;
  VkDescriptorSetLayoutCreateInfo layout = { VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO };
  layout.bindingCount = 1;
  layout.pBindings = &binding;
  r = vkCreateDescriptorSetLayout(G.device, &layout, NULL, &G.setLayout);
  if (r != VK_SUCCESS) return fail("vkCreateDescriptorSetLayout", r);
  VkPipelineLayoutCreateInfo pl = { VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO };
  pl.setLayoutCount = 1;
  pl.pSetLayouts = &G.setLayout;
  r = vkCreatePipelineLayout(G.device, &pl, NULL, &G.pipelineLayout);
  if (r != VK_SUCCESS) return fail("vkCreatePipelineLayout", r);

  /* the format of the framebuffers: UNORM, so the blending happens in sRGB space (the default of 2D) */
  uint32_t fcount = 0;
  vkGetPhysicalDeviceSurfaceFormatsKHR(G.gpu, surface, &fcount, NULL);
  VkSurfaceFormatKHR formats[64];
  if (fcount > 64) fcount = 64;
  vkGetPhysicalDeviceSurfaceFormatsKHR(G.gpu, surface, &fcount, formats);
  G.format = formats[0].format;
  G.colorSpace = formats[0].colorSpace;
  for (uint32_t i = 0; i < fcount; i++) {
    if ((formats[i].format == VK_FORMAT_B8G8R8A8_UNORM || formats[i].format == VK_FORMAT_R8G8B8A8_UNORM)
        && formats[i].colorSpace == VK_COLOR_SPACE_SRGB_NONLINEAR_KHR) {
      G.format = formats[i].format;
      G.colorSpace = formats[i].colorSpace;
      break;
    }
  }

  VkAttachmentDescription color = { 0 };
  color.format = G.format;
  color.samples = VK_SAMPLE_COUNT_1_BIT;
  color.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
  color.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
  color.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
  color.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
  color.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
  color.finalLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
  VkAttachmentReference ref = { 0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL };
  VkSubpassDescription sub = { 0 };
  sub.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
  sub.colorAttachmentCount = 1;
  sub.pColorAttachments = &ref;
  VkSubpassDependency dep = { 0 };
  dep.srcSubpass = VK_SUBPASS_EXTERNAL;
  dep.dstSubpass = 0;
  dep.srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
  dep.dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
  dep.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
  VkRenderPassCreateInfo rp = { VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO };
  rp.attachmentCount = 1;
  rp.pAttachments = &color;
  rp.subpassCount = 1;
  rp.pSubpasses = &sub;
  rp.dependencyCount = 1;
  rp.pDependencies = &dep;
  r = vkCreateRenderPass(G.device, &rp, NULL, &G.renderPass);
  if (r != VK_SUCCESS) return fail("vkCreateRenderPass", r);

  /* the sprite pipeline */
  VkShaderModuleCreateInfo vsi = { VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO };
  vsi.codeSize = sizeof sprite_vert_spv;
  vsi.pCode = sprite_vert_spv;
  VkShaderModule vs, fs;
  r = vkCreateShaderModule(G.device, &vsi, NULL, &vs);
  if (r != VK_SUCCESS) return fail("vkCreateShaderModule (vertex)", r);
  VkShaderModuleCreateInfo fsi = { VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO };
  fsi.codeSize = sizeof sprite_frag_spv;
  fsi.pCode = sprite_frag_spv;
  r = vkCreateShaderModule(G.device, &fsi, NULL, &fs);
  if (r != VK_SUCCESS) return fail("vkCreateShaderModule (fragment)", r);
  VkPipelineShaderStageCreateInfo stages[2] = { { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO }, { VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO } };
  stages[0].stage = VK_SHADER_STAGE_VERTEX_BIT;
  stages[0].module = vs;
  stages[0].pName = "main";
  stages[1].stage = VK_SHADER_STAGE_FRAGMENT_BIT;
  stages[1].module = fs;
  stages[1].pName = "main";
  VkVertexInputBindingDescription vbind = { 0, sizeof(Vertex), VK_VERTEX_INPUT_RATE_VERTEX };
  VkVertexInputAttributeDescription attrs[3] = {
    { 0, 0, VK_FORMAT_R32G32_SFLOAT, offsetof(Vertex, x) },
    { 1, 0, VK_FORMAT_R32G32_SFLOAT, offsetof(Vertex, u) },
    { 2, 0, VK_FORMAT_R32G32B32A32_SFLOAT, offsetof(Vertex, r) },
  };
  VkPipelineVertexInputStateCreateInfo vin = { VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO };
  vin.vertexBindingDescriptionCount = 1;
  vin.pVertexBindingDescriptions = &vbind;
  vin.vertexAttributeDescriptionCount = 3;
  vin.pVertexAttributeDescriptions = attrs;
  VkPipelineInputAssemblyStateCreateInfo ia = { VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO };
  ia.topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
  VkPipelineViewportStateCreateInfo vp = { VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO };
  vp.viewportCount = 1;
  vp.scissorCount = 1;
  VkPipelineRasterizationStateCreateInfo rs = { VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO };
  rs.polygonMode = VK_POLYGON_MODE_FILL;
  rs.cullMode = VK_CULL_MODE_NONE;   /* a mirrored sprite (negative scale) is still drawn */
  rs.frontFace = VK_FRONT_FACE_CLOCKWISE;
  rs.lineWidth = 1.0f;
  VkPipelineMultisampleStateCreateInfo ms = { VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO };
  ms.rasterizationSamples = VK_SAMPLE_COUNT_1_BIT;
  VkPipelineColorBlendAttachmentState blend = { 0 };
  blend.blendEnable = VK_TRUE;   /* premultiplied alpha: result = source + destination * (1 - source.alpha) */
  blend.srcColorBlendFactor = VK_BLEND_FACTOR_ONE;
  blend.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
  blend.colorBlendOp = VK_BLEND_OP_ADD;
  blend.srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
  blend.dstAlphaBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_SRC_ALPHA;
  blend.alphaBlendOp = VK_BLEND_OP_ADD;
  blend.colorWriteMask = VK_COLOR_COMPONENT_R_BIT | VK_COLOR_COMPONENT_G_BIT | VK_COLOR_COMPONENT_B_BIT | VK_COLOR_COMPONENT_A_BIT;
  VkPipelineColorBlendStateCreateInfo cb = { VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO };
  cb.attachmentCount = 1;
  cb.pAttachments = &blend;
  VkDynamicState dyn[2] = { VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR };
  VkPipelineDynamicStateCreateInfo ds = { VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO };
  ds.dynamicStateCount = 2;
  ds.pDynamicStates = dyn;
  VkGraphicsPipelineCreateInfo gp = { VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO };
  gp.stageCount = 2;
  gp.pStages = stages;
  gp.pVertexInputState = &vin;
  gp.pInputAssemblyState = &ia;
  gp.pViewportState = &vp;
  gp.pRasterizationState = &rs;
  gp.pMultisampleState = &ms;
  gp.pColorBlendState = &cb;
  gp.pDynamicState = &ds;
  gp.layout = G.pipelineLayout;
  gp.renderPass = G.renderPass;
  r = vkCreateGraphicsPipelines(G.device, VK_NULL_HANDLE, 1, &gp, NULL, &G.pipeline);
  vkDestroyShaderModule(G.device, vs, NULL);
  vkDestroyShaderModule(G.device, fs, NULL);
  if (r != VK_SUCCESS) return fail("vkCreateGraphicsPipelines", r);
  return 0;
}

/* ---------------------------------------------------------------- swapchain */

static void destroySwapchain(Window* w) {
  for (uint32_t i = 0; i < w->imageCount; i++) {
    vkDestroyFramebuffer(G.device, w->framebuffers[i], NULL);
    vkDestroyImageView(G.device, w->views[i], NULL);
    vkDestroySemaphore(G.device, w->renderDone[i], NULL);
  }
  w->imageCount = 0;
  if (w->swapchain != VK_NULL_HANDLE) {
    vkDestroySwapchainKHR(G.device, w->swapchain, NULL);
    w->swapchain = VK_NULL_HANDLE;
  }
}

/* 0: built; 1: the window has no size now (minimized); <0: an error */
static int32_t makeSwapchain(Window* w) {
  int fw = 0, fh = 0;
  glfwGetFramebufferSize(w->glfw, &fw, &fh);
  if (fw <= 0 || fh <= 0) return 1;
  VkSurfaceCapabilitiesKHR caps;
  vkGetPhysicalDeviceSurfaceCapabilitiesKHR(G.gpu, w->surface, &caps);
  VkExtent2D extent = caps.currentExtent;
  if (extent.width == 0xFFFFFFFFu) {
    extent.width = (uint32_t)fw;
    extent.height = (uint32_t)fh;
  }
  if (extent.width == 0 || extent.height == 0) return 1;
  uint32_t count = caps.minImageCount + 1;
  if (caps.maxImageCount > 0 && count > caps.maxImageCount) count = caps.maxImageCount;
  if (count > MAX_IMAGES) count = MAX_IMAGES;
  VkSwapchainCreateInfoKHR info = { VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR };
  info.surface = w->surface;
  info.minImageCount = count;
  info.imageFormat = G.format;
  info.imageColorSpace = G.colorSpace;
  info.imageExtent = extent;
  info.imageArrayLayers = 1;
  info.imageUsage = VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT;
  info.imageSharingMode = VK_SHARING_MODE_EXCLUSIVE;
  info.preTransform = caps.currentTransform;
  info.compositeAlpha = VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR;
  info.presentMode = VK_PRESENT_MODE_FIFO_KHR;   /* always available: vsync */
  info.clipped = VK_TRUE;
  VkResult r = vkCreateSwapchainKHR(G.device, &info, NULL, &w->swapchain);
  if (r != VK_SUCCESS) return fail("vkCreateSwapchainKHR", r);
  w->extent = extent;
  vkGetSwapchainImagesKHR(G.device, w->swapchain, &w->imageCount, NULL);
  if (w->imageCount > MAX_IMAGES) w->imageCount = MAX_IMAGES;
  vkGetSwapchainImagesKHR(G.device, w->swapchain, &w->imageCount, w->images);
  for (uint32_t i = 0; i < w->imageCount; i++) {
    VkImageViewCreateInfo view = { VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO };
    view.image = w->images[i];
    view.viewType = VK_IMAGE_VIEW_TYPE_2D;
    view.format = G.format;
    view.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
    view.subresourceRange.levelCount = 1;
    view.subresourceRange.layerCount = 1;
    r = vkCreateImageView(G.device, &view, NULL, &w->views[i]);
    if (r != VK_SUCCESS) return fail("vkCreateImageView (swapchain)", r);
    VkFramebufferCreateInfo fb = { VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO };
    fb.renderPass = G.renderPass;
    fb.attachmentCount = 1;
    fb.pAttachments = &w->views[i];
    fb.width = extent.width;
    fb.height = extent.height;
    fb.layers = 1;
    r = vkCreateFramebuffer(G.device, &fb, NULL, &w->framebuffers[i]);
    if (r != VK_SUCCESS) return fail("vkCreateFramebuffer", r);
    VkSemaphoreCreateInfo sem = { VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
    vkCreateSemaphore(G.device, &sem, NULL, &w->renderDone[i]);
  }
  return 0;
}

static int32_t rebuildSwapchain(Window* w) {
  vkDeviceWaitIdle(G.device);
  destroySwapchain(w);
  return makeSwapchain(w);
}

/* ---------------------------------------------------------------- windows */

GFXC_API int32_t gfxc_window_attach(void* glfw_window) {
  if (!G.ready) return fail("gfxc_init was not called", VK_ERROR_INITIALIZATION_FAILED);
  int32_t id = -1;
  for (int32_t i = 0; i < MAX_WINDOWS; i++) {
    if (!G.windows[i].used) { id = i; break; }
  }
  if (id < 0) return fail("too many windows", VK_ERROR_TOO_MANY_OBJECTS);
  Window* w = &G.windows[id];
  memset(w, 0, sizeof *w);
  w->glfw = (GLFWwindow*)glfw_window;
  VkResult r = glfwCreateWindowSurface(G.instance, w->glfw, NULL, &w->surface);
  if (r != VK_SUCCESS) return fail("glfwCreateWindowSurface (was the window made with GLFW_CLIENT_API = GLFW_NO_API?)", r);
  if (G.device == VK_NULL_HANDLE) {
    if (makeDevice(w->surface) < 0) return -1;
  }
  VkCommandBufferAllocateInfo cmd = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO };
  cmd.commandPool = G.pool;
  cmd.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
  cmd.commandBufferCount = FRAMES;
  vkAllocateCommandBuffers(G.device, &cmd, w->cmd);
  for (int f = 0; f < FRAMES; f++) {
    VkSemaphoreCreateInfo sem = { VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO };
    vkCreateSemaphore(G.device, &sem, NULL, &w->imageReady[f]);
    VkFenceCreateInfo fence = { VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
    fence.flags = VK_FENCE_CREATE_SIGNALED_BIT;
    vkCreateFence(G.device, &fence, NULL, &w->inFlight[f]);
    if (makeBuffer(sizeof(Vertex) * 6 * MAX_QUADS, VK_BUFFER_USAGE_VERTEX_BUFFER_BIT,
                   VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT, &w->vbuf[f], &w->vmem[f]) < 0) return -1;
    vkMapMemory(G.device, w->vmem[f], 0, VK_WHOLE_SIZE, 0, (void**)&w->vmap[f]);
  }
  if (makeSwapchain(w) < 0) return -1;
  w->used = 1;
  TRACE("window %d attached, %ux%u, %u images", id, w->extent.width, w->extent.height, w->imageCount);
  return id;
}

static Window* windowOf(int32_t id) {
  if (id < 0 || id >= MAX_WINDOWS || !G.windows[id].used) {
    fail("not a window of gfxcore", VK_ERROR_UNKNOWN);
    return NULL;
  }
  return &G.windows[id];
}

GFXC_API void gfxc_window_detach(int32_t id) {
  Window* w = windowOf(id);
  if (w == NULL) return;
  vkDeviceWaitIdle(G.device);
  destroySwapchain(w);
  for (int f = 0; f < FRAMES; f++) {
    vkDestroySemaphore(G.device, w->imageReady[f], NULL);
    vkDestroyFence(G.device, w->inFlight[f], NULL);
    vkUnmapMemory(G.device, w->vmem[f]);
    vkDestroyBuffer(G.device, w->vbuf[f], NULL);
    vkFreeMemory(G.device, w->vmem[f], NULL);
  }
  vkFreeCommandBuffers(G.device, G.pool, FRAMES, w->cmd);
  vkDestroySurfaceKHR(G.instance, w->surface, NULL);   /* before the OS window is destroyed (specs-gfx-core.md 2.2) */
  w->used = 0;
}

/* ---------------------------------------------------------------- textures */

GFXC_API int32_t gfxc_texture_create(const uint8_t* pixels, uint32_t width, uint32_t height, int32_t nearest) {
  if (G.device == VK_NULL_HANDLE) return fail("a texture needs a window first (the device is made with the first window)", VK_ERROR_INITIALIZATION_FAILED);
  if (width == 0 || height == 0 || pixels == NULL) return fail("a texture needs pixels and a size", VK_ERROR_FORMAT_NOT_SUPPORTED);
  int32_t id = -1;
  for (int32_t i = 0; i < MAX_TEXTURES; i++) {
    if (!G.textures[i].used) { id = i; break; }
  }
  if (id < 0) return fail("too many textures", VK_ERROR_TOO_MANY_OBJECTS);
  Texture* t = &G.textures[id];
  memset(t, 0, sizeof *t);
  VkDeviceSize size = (VkDeviceSize)width * height * 4;
  VkBuffer staging;
  VkDeviceMemory stagingMem;
  if (makeBuffer(size, VK_BUFFER_USAGE_TRANSFER_SRC_BIT, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT, &staging, &stagingMem) < 0) return -1;
  void* map;
  vkMapMemory(G.device, stagingMem, 0, size, 0, &map);
  memcpy(map, pixels, (size_t)size);
  vkUnmapMemory(G.device, stagingMem);

  VkImageCreateInfo img = { VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO };
  img.imageType = VK_IMAGE_TYPE_2D;
  img.format = VK_FORMAT_R8G8B8A8_UNORM;   /* the sRGB bytes as they are: sRGB-space blending (2D default) */
  img.extent.width = width;
  img.extent.height = height;
  img.extent.depth = 1;
  img.mipLevels = 1;
  img.arrayLayers = 1;
  img.samples = VK_SAMPLE_COUNT_1_BIT;
  img.tiling = VK_IMAGE_TILING_OPTIMAL;
  img.usage = VK_IMAGE_USAGE_TRANSFER_DST_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
  img.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
  VkResult r = vkCreateImage(G.device, &img, NULL, &t->image);
  if (r != VK_SUCCESS) return fail("vkCreateImage", r);
  VkMemoryRequirements req;
  vkGetImageMemoryRequirements(G.device, t->image, &req);
  VkMemoryAllocateInfo alloc = { VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO };
  alloc.allocationSize = req.size;
  int32_t type = memoryType(req.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
  if (type < 0) return fail("no memory type for a texture", VK_ERROR_OUT_OF_DEVICE_MEMORY);
  alloc.memoryTypeIndex = (uint32_t)type;
  r = vkAllocateMemory(G.device, &alloc, NULL, &t->memory);
  if (r != VK_SUCCESS) return fail("vkAllocateMemory (texture)", r);
  vkBindImageMemory(G.device, t->image, t->memory, 0);

  VkCommandBuffer cmd = beginOnce();
  VkImageMemoryBarrier toDst = { VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER };
  toDst.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
  toDst.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
  toDst.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
  toDst.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
  toDst.image = t->image;
  toDst.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
  toDst.subresourceRange.levelCount = 1;
  toDst.subresourceRange.layerCount = 1;
  toDst.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
  vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, NULL, 0, NULL, 1, &toDst);
  VkBufferImageCopy copy = { 0 };
  copy.imageSubresource.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
  copy.imageSubresource.layerCount = 1;
  copy.imageExtent.width = width;
  copy.imageExtent.height = height;
  copy.imageExtent.depth = 1;
  vkCmdCopyBufferToImage(cmd, staging, t->image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
  VkImageMemoryBarrier toRead = toDst;
  toRead.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
  toRead.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
  toRead.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
  toRead.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
  vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, NULL, 0, NULL, 1, &toRead);
  endOnce(cmd);
  vkDestroyBuffer(G.device, staging, NULL);
  vkFreeMemory(G.device, stagingMem, NULL);

  VkImageViewCreateInfo view = { VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO };
  view.image = t->image;
  view.viewType = VK_IMAGE_VIEW_TYPE_2D;
  view.format = VK_FORMAT_R8G8B8A8_UNORM;
  view.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
  view.subresourceRange.levelCount = 1;
  view.subresourceRange.layerCount = 1;
  r = vkCreateImageView(G.device, &view, NULL, &t->view);
  if (r != VK_SUCCESS) return fail("vkCreateImageView (texture)", r);
  VkSamplerCreateInfo samp = { VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO };
  samp.magFilter = nearest ? VK_FILTER_NEAREST : VK_FILTER_LINEAR;
  samp.minFilter = nearest ? VK_FILTER_NEAREST : VK_FILTER_LINEAR;
  samp.addressModeU = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
  samp.addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
  samp.addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE;
  samp.maxLod = 0.0f;
  r = vkCreateSampler(G.device, &samp, NULL, &t->sampler);
  if (r != VK_SUCCESS) return fail("vkCreateSampler", r);
  VkDescriptorSetAllocateInfo dsa = { VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO };
  dsa.descriptorPool = G.descriptorPool;
  dsa.descriptorSetCount = 1;
  dsa.pSetLayouts = &G.setLayout;
  r = vkAllocateDescriptorSets(G.device, &dsa, &t->set);
  if (r != VK_SUCCESS) return fail("vkAllocateDescriptorSets", r);
  VkDescriptorImageInfo di = { t->sampler, t->view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL };
  VkWriteDescriptorSet write = { VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET };
  write.dstSet = t->set;
  write.dstBinding = 0;
  write.descriptorCount = 1;
  write.descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER;
  write.pImageInfo = &di;
  vkUpdateDescriptorSets(G.device, 1, &write, 0, NULL);
  t->used = 1;
  return id;
}

GFXC_API void gfxc_texture_destroy(int32_t id) {
  if (id < 0 || id >= MAX_TEXTURES || !G.textures[id].used) return;
  Texture* t = &G.textures[id];
  vkDeviceWaitIdle(G.device);   /* simple, not fast: the frames in flight may still read it */
  vkFreeDescriptorSets(G.device, G.descriptorPool, 1, &t->set);
  vkDestroySampler(G.device, t->sampler, NULL);
  vkDestroyImageView(G.device, t->view, NULL);
  vkDestroyImage(G.device, t->image, NULL);
  vkFreeMemory(G.device, t->memory, NULL);
  t->used = 0;
}

/* ---------------------------------------------------------------- fonts (specs-gfx-core.md 2.7) */

#define FONT_PAD 1   /* empty pixels around each character in the atlas, so the filtering does not mix neighbours */

GFXC_API int32_t gfxc_font_create(const uint8_t* ttf, uint32_t ttfSize, float pixelHeight, const uint32_t* codepoints, uint32_t count,
                                  int32_t nearest, float* metrics, float* line, uint32_t* width, uint32_t* height) {
  if (ttf == NULL || ttfSize < 12) return fail("the font data is empty", VK_ERROR_FORMAT_NOT_SUPPORTED);
  if (pixelHeight < 1 || pixelHeight > 1024) return fail("the font size must be from 1 to 1024 pixels", VK_ERROR_FORMAT_NOT_SUPPORTED);
  TRACE("font data %u bytes: %02x %02x %02x %02x, %u characters", ttfSize, ttf[0], ttf[1], ttf[2], ttf[3], count);
  int offset = stbtt_GetFontOffsetForIndex(ttf, 0);
  stbtt_fontinfo font;
  if (offset < 0 || (uint32_t)offset >= ttfSize || !stbtt_InitFont(&font, ttf, offset)) return fail("the data is not a TrueType font", VK_ERROR_FORMAT_NOT_SUPPORTED);
  float scale = stbtt_ScaleForPixelHeight(&font, pixelHeight);
  int ascent, descent, gap;
  stbtt_GetFontVMetrics(&font, &ascent, &descent, &gap);
  line[0] = ascent * scale;
  line[1] = -descent * scale;
  line[2] = gap * scale;

  /* the boxes of the characters, then a shelf packing: rows of characters, as wide as the atlas */
  int* glyphs = (int*)calloc(count > 0 ? count : 1, sizeof(int));
  if (glyphs == NULL) return fail("out of memory (font)", VK_ERROR_OUT_OF_HOST_MEMORY);
  uint64_t area = 0;
  int widest = 1;
  for (uint32_t i = 0; i < count; i++) {
    float* m = metrics + i * 7;
    memset(m, 0, 7 * sizeof(float));
    glyphs[i] = stbtt_FindGlyphIndex(&font, (int)codepoints[i]);
    if (glyphs[i] == 0 && codepoints[i] != 0) { m[6] = -1; continue; }   /* the font does not have it */
    int adv, lsb, x0, y0, x1, y1;
    stbtt_GetGlyphHMetrics(&font, glyphs[i], &adv, &lsb);
    stbtt_GetGlyphBitmapBox(&font, glyphs[i], scale, scale, &x0, &y0, &x1, &y1);
    m[2] = (float)(x1 - x0);
    m[3] = (float)(y1 - y0);
    m[4] = (float)x0;
    m[5] = (float)y0;
    m[6] = adv * scale;
    area += (uint64_t)(x1 - x0 + 2 * FONT_PAD) * (uint64_t)(y1 - y0 + 2 * FONT_PAD);
    if (x1 - x0 + 2 * FONT_PAD > widest) widest = x1 - x0 + 2 * FONT_PAD;
  }
  uint32_t w = 64;
  while ((uint64_t)w * w < area * 5 / 4 || w < (uint32_t)widest) w *= 2;
  uint32_t x = 0, y = 0, rowHeight = 0;
  for (uint32_t i = 0; i < count; i++) {
    float* m = metrics + i * 7;
    if (m[6] < 0 || m[2] == 0 || m[3] == 0) continue;
    uint32_t cw = (uint32_t)m[2] + 2 * FONT_PAD, ch = (uint32_t)m[3] + 2 * FONT_PAD;
    if (x + cw > w) { x = 0; y += rowHeight; rowHeight = 0; }
    m[0] = (float)(x + FONT_PAD);
    m[1] = (float)(y + FONT_PAD);
    x += cw;
    if (ch > rowHeight) rowHeight = ch;
  }
  uint32_t h = 1;
  while (h < y + rowHeight) h *= 2;

  /* the characters as coverage, then white premultiplied pixels (r = g = b = a = coverage) */
  uint8_t* gray = (uint8_t*)calloc((size_t)w * h, 1);
  uint8_t* rgba = (uint8_t*)malloc((size_t)w * h * 4);
  if (gray == NULL || rgba == NULL) {
    free(glyphs); free(gray); free(rgba);
    return fail("out of memory (font atlas)", VK_ERROR_OUT_OF_HOST_MEMORY);
  }
  for (uint32_t i = 0; i < count; i++) {
    float* m = metrics + i * 7;
    if (m[6] < 0 || m[2] == 0 || m[3] == 0) continue;
    stbtt_MakeGlyphBitmap(&font, gray + (size_t)m[1] * w + (size_t)m[0], (int)m[2], (int)m[3], (int)w, scale, scale, glyphs[i]);
  }
  for (size_t i = 0; i < (size_t)w * h; i++) {
    rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = rgba[i * 4 + 3] = gray[i];
  }
  int32_t id = gfxc_texture_create(rgba, w, h, nearest);
  free(glyphs);
  free(gray);
  free(rgba);
  *width = w;
  *height = h;
  TRACE("font %u characters at %.1f pixels: atlas %ux%u, texture %d", count, pixelHeight, w, h, id);
  return id;
}

/* the family name of a TTF (name 1), as UTF-8; "" when it has none */
static char fontName[256];
GFXC_API const char* gfxc_font_name(const uint8_t* ttf, uint32_t ttfSize) {
  fontName[0] = 0;
  if (ttf == NULL || ttfSize < 12) return fontName;
  int offset = stbtt_GetFontOffsetForIndex(ttf, 0);
  stbtt_fontinfo font;
  if (offset < 0 || (uint32_t)offset >= ttfSize || !stbtt_InitFont(&font, ttf, offset)) return fontName;
  int len = 0;
  const char* s = stbtt_GetFontNameString(&font, &len, STBTT_PLATFORM_ID_MICROSOFT, STBTT_MS_EID_UNICODE_BMP, STBTT_MS_LANG_ENGLISH, 1);
  size_t o = 0;
  if (s != NULL) {   /* UTF-16 big endian, characters of the BMP */
    for (int i = 0; i + 1 < len && o + 4 < sizeof fontName; i += 2) {
      unsigned c = ((unsigned)(uint8_t)s[i] << 8) | (uint8_t)s[i + 1];
      if (c < 0x80) fontName[o++] = (char)c;
      else if (c < 0x800) { fontName[o++] = (char)(0xC0 | (c >> 6)); fontName[o++] = (char)(0x80 | (c & 0x3F)); }
      else { fontName[o++] = (char)(0xE0 | (c >> 12)); fontName[o++] = (char)(0x80 | ((c >> 6) & 0x3F)); fontName[o++] = (char)(0x80 | (c & 0x3F)); }
    }
  } else {
    s = stbtt_GetFontNameString(&font, &len, STBTT_PLATFORM_ID_MAC, STBTT_MAC_EID_ROMAN, STBTT_MAC_LANG_ENGLISH, 1);
    for (int i = 0; s != NULL && i < len && o + 1 < sizeof fontName; i++) {
      if ((uint8_t)s[i] < 0x80) fontName[o++] = s[i];
    }
  }
  fontName[o] = 0;
  return fontName;
}

/* ---------------------------------------------------------------- frames */

static void flush(Window* w) {
  uint32_t count = w->quadCount - w->batchStart;
  if (count == 0 || w->batchTexture < 0) return;
  VkCommandBuffer cmd = w->cmd[w->frame];
  vkCmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, G.pipelineLayout, 0, 1, &G.textures[w->batchTexture].set, 0, NULL);
  vkCmdDraw(cmd, count * 6, 1, w->batchStart * 6, 0);
  w->batchStart = w->quadCount;
}

static void setViewport(Window* w, float x, float y, float width, float height) {
  VkCommandBuffer cmd = w->cmd[w->frame];
  VkViewport vp = { x, y, width, height, 0.0f, 1.0f };
  vkCmdSetViewport(cmd, 0, 1, &vp);
  VkRect2D sc;
  sc.offset.x = x < 0 ? 0 : (int32_t)x;
  sc.offset.y = y < 0 ? 0 : (int32_t)y;
  sc.extent.width = width < 0 ? 0 : (uint32_t)width;
  sc.extent.height = height < 0 ? 0 : (uint32_t)height;
  vkCmdSetScissor(cmd, 0, 1, &sc);
}

GFXC_API int32_t gfxc_frame_begin(int32_t id, float r, float g, float b, float a) {
  Window* w = windowOf(id);
  if (w == NULL) return -1;
  if (w->recording) return fail("gfxc_frame_begin: the previous frame was not ended", VK_ERROR_UNKNOWN);
  int fw = 0, fh = 0;
  glfwGetFramebufferSize(w->glfw, &fw, &fh);
  if (fw <= 0 || fh <= 0) { TRACE("frame skipped: framebuffer %dx%d", fw, fh); return 0; }   /* minimized */
  if (w->swapchain == VK_NULL_HANDLE || (uint32_t)fw != w->extent.width || (uint32_t)fh != w->extent.height) {
    int32_t made = rebuildSwapchain(w);
    if (made != 0) return made < 0 ? -1 : 0;
  }
  TRACE("frame begin: wait fence %u", w->frame);
  vkWaitForFences(G.device, 1, &w->inFlight[w->frame], VK_TRUE, UINT64_MAX);
  TRACE("frame begin: acquire");
  VkResult res = vkAcquireNextImageKHR(G.device, w->swapchain, UINT64_MAX, w->imageReady[w->frame], VK_NULL_HANDLE, &w->image);
  if (res == VK_ERROR_OUT_OF_DATE_KHR) {
    rebuildSwapchain(w);
    return 0;
  }
  if (res != VK_SUCCESS && res != VK_SUBOPTIMAL_KHR) return fail("vkAcquireNextImageKHR", res);
  vkResetFences(G.device, 1, &w->inFlight[w->frame]);
  VkCommandBuffer cmd = w->cmd[w->frame];
  vkResetCommandBuffer(cmd, 0);
  VkCommandBufferBeginInfo begin = { VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO };
  begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
  vkBeginCommandBuffer(cmd, &begin);
  VkClearValue clear;
  clear.color.float32[0] = r * a;   /* premultiplied */
  clear.color.float32[1] = g * a;
  clear.color.float32[2] = b * a;
  clear.color.float32[3] = a;
  VkRenderPassBeginInfo rp = { VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO };
  rp.renderPass = G.renderPass;
  rp.framebuffer = w->framebuffers[w->image];
  rp.renderArea.extent = w->extent;
  rp.clearValueCount = 1;
  rp.pClearValues = &clear;
  vkCmdBeginRenderPass(cmd, &rp, VK_SUBPASS_CONTENTS_INLINE);
  vkCmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, G.pipeline);
  VkDeviceSize offset = 0;
  vkCmdBindVertexBuffers(cmd, 0, 1, &w->vbuf[w->frame], &offset);
  setViewport(w, 0, 0, (float)w->extent.width, (float)w->extent.height);
  w->recording = 1;
  w->quadCount = 0;
  w->batchStart = 0;
  w->batchTexture = -1;
  return 1;
}

GFXC_API int32_t gfxc_frame_size(int32_t id, uint32_t* width, uint32_t* height) {
  Window* w = windowOf(id);
  if (w == NULL) return -1;
  *width = w->extent.width;
  *height = w->extent.height;
  return 0;
}

GFXC_API void gfxc_set_viewport(int32_t id, float x, float y, float width, float height) {
  Window* w = windowOf(id);
  if (w == NULL || !w->recording) return;
  flush(w);
  setViewport(w, x, y, width, height);
}

GFXC_API int32_t gfxc_draw_quad(int32_t id, int32_t texture, float a, float b, float c, float d, float tx, float ty,
                                float u0, float v0, float u1, float v1, float r, float g, float bl, float al) {
  Window* w = windowOf(id);
  if (w == NULL || !w->recording) return -1;
  if (texture < 0 || texture >= MAX_TEXTURES || !G.textures[texture].used) return fail("not a texture of gfxcore", VK_ERROR_UNKNOWN);
  if (w->quadCount >= MAX_QUADS) return fail("too many quads in one frame", VK_ERROR_TOO_MANY_OBJECTS);
  if (texture != w->batchTexture) {
    flush(w);
    w->batchTexture = texture;
  }
  float pr = r * al, pg = g * al, pb = bl * al;   /* the tint is straight: premultiplied here */
  float cx[4] = { 0, 1, 1, 0 }, cy[4] = { 0, 0, 1, 1 };
  float cu[4] = { u0, u1, u1, u0 }, cv[4] = { v0, v0, v1, v1 };
  Vertex corner[4];
  for (int i = 0; i < 4; i++) {
    corner[i].x = a * cx[i] + c * cy[i] + tx;
    corner[i].y = b * cx[i] + d * cy[i] + ty;
    corner[i].u = cu[i];
    corner[i].v = cv[i];
    corner[i].r = pr;
    corner[i].g = pg;
    corner[i].b = pb;
    corner[i].a = al;
  }
  Vertex* out = w->vmap[w->frame] + w->quadCount * 6;
  out[0] = corner[0]; out[1] = corner[1]; out[2] = corner[2];
  out[3] = corner[0]; out[4] = corner[2]; out[5] = corner[3];
  w->quadCount++;
  return 0;
}

GFXC_API int32_t gfxc_frame_end(int32_t id) {
  Window* w = windowOf(id);
  if (w == NULL || !w->recording) return -1;
  flush(w);
  VkCommandBuffer cmd = w->cmd[w->frame];
  vkCmdEndRenderPass(cmd);
  vkEndCommandBuffer(cmd);
  w->recording = 0;
  VkPipelineStageFlags wait = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
  VkSubmitInfo submit = { VK_STRUCTURE_TYPE_SUBMIT_INFO };
  submit.waitSemaphoreCount = 1;
  submit.pWaitSemaphores = &w->imageReady[w->frame];
  submit.pWaitDstStageMask = &wait;
  submit.commandBufferCount = 1;
  submit.pCommandBuffers = &cmd;
  submit.signalSemaphoreCount = 1;
  submit.pSignalSemaphores = &w->renderDone[w->image];
  VkResult r = vkQueueSubmit(G.queue, 1, &submit, w->inFlight[w->frame]);
  if (r != VK_SUCCESS) return fail("vkQueueSubmit", r);
  VkPresentInfoKHR present = { VK_STRUCTURE_TYPE_PRESENT_INFO_KHR };
  present.waitSemaphoreCount = 1;
  present.pWaitSemaphores = &w->renderDone[w->image];
  present.swapchainCount = 1;
  present.pSwapchains = &w->swapchain;
  present.pImageIndices = &w->image;
  r = vkQueuePresentKHR(G.queue, &present);
  TRACE("frame end: present %d", (int)r);
  w->frame = (w->frame + 1) % FRAMES;
  if (r == VK_ERROR_OUT_OF_DATE_KHR || r == VK_SUBOPTIMAL_KHR) {
    rebuildSwapchain(w);
    return 0;
  }
  if (r != VK_SUCCESS) return fail("vkQueuePresentKHR", r);
  return 0;
}

/* ---------------------------------------------------------------- end */

GFXC_API void gfxc_shutdown(void) {
  if (!G.ready) return;
  if (G.device != VK_NULL_HANDLE) {
    vkDeviceWaitIdle(G.device);
    for (int32_t i = 0; i < MAX_WINDOWS; i++) {
      if (G.windows[i].used) gfxc_window_detach(i);
    }
    for (int32_t i = 0; i < MAX_TEXTURES; i++) {
      if (G.textures[i].used) gfxc_texture_destroy(i);
    }
    vkDestroyPipeline(G.device, G.pipeline, NULL);
    vkDestroyRenderPass(G.device, G.renderPass, NULL);
    vkDestroyPipelineLayout(G.device, G.pipelineLayout, NULL);
    vkDestroyDescriptorSetLayout(G.device, G.setLayout, NULL);
    vkDestroyDescriptorPool(G.device, G.descriptorPool, NULL);
    vkDestroyCommandPool(G.device, G.pool, NULL);
    vkDestroyDevice(G.device, NULL);
  }
  vkDestroyInstance(G.instance, NULL);
  memset(&G, 0, sizeof G);
}
