/* R-256 proof, run only by the "GPU tests on Mesa lavapipe" step of ci.yml.
 *
 * Leaks on purpose from a callback the Vulkan loader calls (the allocation callbacks of
 * vkCreateInstance), so the leaked block's allocation stack runs through libvulkan.so.1. With
 * tests/sanitizers/lsan-vulkan-driver.supp in force, LeakSanitizer must still report it: the
 * suppression names the lavapipe driver only, not the loader, so a leak of the toolkit's own code
 * reached through the loader is never hidden. The step fails if this program exits cleanly.
 *
 * Build: gcc -fsanitize=address -g leak_through_loader.c -ldl  (Vulkan headers from libvulkan-dev)
 */
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <vulkan/vulkan.h>

static void* VKAPI_PTR leaky_alloc(void* user, size_t size, size_t align, VkSystemAllocationScope scope) {
    (void)user; (void)scope;
    if (align < sizeof(void*)) align = sizeof(void*);
    void* p = NULL;
    if (posix_memalign(&p, align, size) != 0) return NULL;
    void* leaked = malloc(64);   /* the deliberate leak, made inside the loader's call */
    if (leaked) ((volatile char*)leaked)[0] = 1;
    return p;
}
static void* VKAPI_PTR plain_realloc(void* user, void* old, size_t size, size_t align, VkSystemAllocationScope scope) {
    (void)user; (void)align; (void)scope;
    return realloc(old, size);
}
static void VKAPI_PTR plain_free(void* user, void* p) { (void)user; free(p); }

int main(void) {
    void* lib = dlopen("libvulkan.so.1", RTLD_NOW | RTLD_LOCAL);
    if (!lib) { fprintf(stderr, "no Vulkan loader: %s\n", dlerror()); return 2; }
    PFN_vkCreateInstance create = (PFN_vkCreateInstance)dlsym(lib, "vkCreateInstance");
    PFN_vkDestroyInstance destroy = (PFN_vkDestroyInstance)dlsym(lib, "vkDestroyInstance");
    if (!create || !destroy) { fprintf(stderr, "loader without vkCreateInstance\n"); return 2; }
    VkAllocationCallbacks cb = {0};
    cb.pfnAllocation = leaky_alloc;
    cb.pfnReallocation = plain_realloc;
    cb.pfnFree = plain_free;
    VkApplicationInfo app = {0};
    app.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO;
    app.apiVersion = VK_API_VERSION_1_1;
    VkInstanceCreateInfo ci = {0};
    ci.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
    ci.pApplicationInfo = &app;
    VkInstance inst = VK_NULL_HANDLE;
    VkResult r = create(&ci, &cb, &inst);
    if (r != VK_SUCCESS) { fprintf(stderr, "vkCreateInstance: %d\n", (int)r); return 2; }
    destroy(inst, &cb);
    return 0;   /* LeakSanitizer turns this into a failure if it reports the leak */
}
