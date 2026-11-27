#define COBJMACROS
#define CONST_VTABLE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl.h>

enum { SELECT_FOLDER = 1001 };

typedef struct {
    IFileDialogEvents events;
    IFileDialogControlEvents controls;
    LONG refs;
    PWSTR folder;
} PickerEvents;

static HRESULT STDMETHODCALLTYPE query(IFileDialogEvents *events, REFIID iid, void **out)
{
    PickerEvents *self = CONTAINING_RECORD(events, PickerEvents, events);
    if (!out) return E_POINTER;
    *out = NULL;
    if (IsEqualIID(iid, &IID_IUnknown) || IsEqualIID(iid, &IID_IFileDialogEvents))
        *out = events;
    else if (IsEqualIID(iid, &IID_IFileDialogControlEvents))
        *out = &self->controls;
    else return E_NOINTERFACE;
    IFileDialogEvents_AddRef(events);
    return S_OK;
}

static ULONG STDMETHODCALLTYPE retain(IFileDialogEvents *events)
{
    PickerEvents *self = CONTAINING_RECORD(events, PickerEvents, events);
    return (ULONG)InterlockedIncrement(&self->refs);
}

static ULONG STDMETHODCALLTYPE release(IFileDialogEvents *events)
{
    PickerEvents *self = CONTAINING_RECORD(events, PickerEvents, events);
    LONG refs = InterlockedDecrement(&self->refs);
    if (!refs) {
        CoTaskMemFree(self->folder);
        CoTaskMemFree(self);
    }
    return (ULONG)refs;
}

static PickerEvents *control_owner(IFileDialogControlEvents *controls)
{
    return CONTAINING_RECORD(controls, PickerEvents, controls);
}

static HRESULT STDMETHODCALLTYPE control_query(IFileDialogControlEvents *controls, REFIID iid, void **out)
{
    return query(&control_owner(controls)->events, iid, out);
}

static ULONG STDMETHODCALLTYPE control_retain(IFileDialogControlEvents *controls)
{
    return retain(&control_owner(controls)->events);
}

static ULONG STDMETHODCALLTYPE control_release(IFileDialogControlEvents *controls)
{
    return release(&control_owner(controls)->events);
}

static BOOL filesystem_folder(IShellItem *item)
{
    SFGAOF attrs = 0;
    const SFGAOF folder = SFGAO_FILESYSTEM | SFGAO_FOLDER;
    return SUCCEEDED(IShellItem_GetAttributes(item, folder | SFGAO_STREAM, &attrs)) &&
        (attrs & (folder | SFGAO_STREAM)) == folder;
}

/* A highlighted directory is the target. On a file or empty selection the button selects the open folder. */
static IShellItem *folder_target(IFileDialog *dialog, BOOL *highlighted)
{
    IShellItem *item = NULL;
    *highlighted = FALSE;
    if (SUCCEEDED(IFileDialog_GetCurrentSelection(dialog, &item))) {
        if (filesystem_folder(item)) {
            *highlighted = TRUE;
            return item;
        }
        IShellItem_Release(item);
    }
    item = NULL;
    if (SUCCEEDED(IFileDialog_GetFolder(dialog, &item))) {
        if (filesystem_folder(item)) return item;
        IShellItem_Release(item);
    }
    return NULL;
}

static HRESULT STDMETHODCALLTYPE selection_changed(IFileDialogEvents *events, IFileDialog *dialog)
{
    (void)events;
    IFileDialogCustomize *ui = NULL;
    if (SUCCEEDED(IFileDialog_QueryInterface(dialog, &IID_IFileDialogCustomize, (void **)&ui))) {
        BOOL highlighted;
        IShellItem *item = folder_target(dialog, &highlighted);
        IFileDialogCustomize_SetControlLabel(ui, SELECT_FOLDER,
            highlighted ? L"Select highlighted folder" : L"Select current folder");
        IFileDialogCustomize_SetControlState(ui, SELECT_FOLDER, item ? CDCS_ENABLEDVISIBLE : CDCS_VISIBLE);
        if (item) IShellItem_Release(item);
        IFileDialogCustomize_Release(ui);
    }
    return S_OK;
}

static HRESULT STDMETHODCALLTYPE button_clicked(IFileDialogControlEvents *controls, IFileDialogCustomize *ui, DWORD id)
{
    if (id != SELECT_FOLDER) return S_OK;
    IFileDialog *dialog = NULL;
    HRESULT hr = IFileDialogCustomize_QueryInterface(ui, &IID_IFileDialog, (void **)&dialog);
    if (SUCCEEDED(hr)) {
        BOOL highlighted;
        IShellItem *item = folder_target(dialog, &highlighted);
        if (item) {
            PickerEvents *self = control_owner(controls);
            CoTaskMemFree(self->folder);
            self->folder = NULL;
            hr = IShellItem_GetDisplayName(item, SIGDN_FILESYSPATH, &self->folder);
            IShellItem_Release(item);
            IFileDialog_Close(dialog, hr);
        }
        IFileDialog_Release(dialog);
    }
    return hr;
}

static HRESULT STDMETHODCALLTYPE allow(IFileDialogEvents *events, IFileDialog *dialog)
{
    (void)events; (void)dialog; return S_OK;
}

static HRESULT STDMETHODCALLTYPE allow_folder(IFileDialogEvents *events, IFileDialog *dialog, IShellItem *folder)
{
    (void)folder; return allow(events, dialog);
}

static HRESULT STDMETHODCALLTYPE share(IFileDialogEvents *events, IFileDialog *dialog, IShellItem *item,
    FDE_SHAREVIOLATION_RESPONSE *response)
{
    (void)item; *response = FDESVR_DEFAULT; return allow(events, dialog);
}

static HRESULT STDMETHODCALLTYPE overwrite(IFileDialogEvents *events, IFileDialog *dialog, IShellItem *item,
    FDE_OVERWRITE_RESPONSE *response)
{
    (void)item; *response = FDEOR_DEFAULT; return allow(events, dialog);
}

static HRESULT STDMETHODCALLTYPE menu_item(IFileDialogControlEvents *controls, IFileDialogCustomize *ui, DWORD id, DWORD item)
{
    (void)controls; (void)ui; (void)id; (void)item; return S_OK;
}

static HRESULT STDMETHODCALLTYPE toggled(IFileDialogControlEvents *controls, IFileDialogCustomize *ui, DWORD id, BOOL checked)
{
    (void)checked; return menu_item(controls, ui, id, 0);
}

static HRESULT STDMETHODCALLTYPE activating(IFileDialogControlEvents *controls, IFileDialogCustomize *ui, DWORD id)
{
    return menu_item(controls, ui, id, 0);
}

static IFileDialogEventsVtbl const event_methods = { query, retain, release, allow, allow_folder,
    selection_changed, selection_changed, share, allow, overwrite };
static IFileDialogControlEventsVtbl const control_methods = { control_query, control_retain, control_release,
    menu_item, button_clicked, toggled, activating };

/* Called from the WPF STA. The caller releases the resulting filesystem path with CoTaskMemFree. */
__declspec(dllexport) HRESULT __cdecl DmChooseTrackingPath(HWND owner, PWSTR *path, BOOL *is_folder)
{
    if (!path || !is_folder) return E_POINTER;
    *path = NULL;
    *is_folder = FALSE;
    IFileOpenDialog *dialog = NULL;
    IFileDialogCustomize *ui = NULL;
    PickerEvents *sink = CoTaskMemAlloc(sizeof(*sink));
    if (!sink) return E_OUTOFMEMORY;
    *sink = (PickerEvents){ { &event_methods }, { &control_methods }, 1, NULL };
    DWORD cookie = 0;
    BOOL advised = FALSE;
    FILEOPENDIALOGOPTIONS options = 0;
    const COMDLG_FILTERSPEC filter = { L"All files", L"*.*" };
    HRESULT hr = CoCreateInstance(&CLSID_FileOpenDialog, NULL, CLSCTX_INPROC_SERVER,
        &IID_IFileOpenDialog, (void **)&dialog);
    if (SUCCEEDED(hr)) hr = IFileOpenDialog_GetOptions(dialog, &options);
    if (SUCCEEDED(hr)) hr = IFileOpenDialog_SetOptions(dialog, options | FOS_FORCEFILESYSTEM | FOS_FILEMUSTEXIST |
        FOS_PATHMUSTEXIST | FOS_NODEREFERENCELINKS);
    if (SUCCEEDED(hr)) hr = IFileOpenDialog_SetTitle(dialog, L"Choose a file or folder to map");
    if (SUCCEEDED(hr)) hr = IFileOpenDialog_SetFileTypes(dialog, 1, &filter);
    if (SUCCEEDED(hr)) hr = IFileOpenDialog_QueryInterface(dialog, &IID_IFileDialogCustomize, (void **)&ui);
    if (SUCCEEDED(hr)) hr = IFileDialogCustomize_AddPushButton(ui, SELECT_FOLDER, L"Select current folder");
    if (SUCCEEDED(hr)) {
        hr = IFileOpenDialog_Advise(dialog, &sink->events, &cookie);
        advised = SUCCEEDED(hr);
    }
    if (SUCCEEDED(hr)) hr = IFileOpenDialog_Show(dialog, owner);
    if (SUCCEEDED(hr)) {
        if (sink->folder) {
            *path = sink->folder;
            sink->folder = NULL;
            *is_folder = TRUE;
        } else {
            IShellItem *item = NULL;
            hr = IFileOpenDialog_GetResult(dialog, &item);
            if (SUCCEEDED(hr)) {
                hr = IShellItem_GetDisplayName(item, SIGDN_FILESYSPATH, path);
                IShellItem_Release(item);
            }
        }
    }
    if (advised) IFileOpenDialog_Unadvise(dialog, cookie);
    if (ui) IFileDialogCustomize_Release(ui);
    if (dialog) IFileOpenDialog_Release(dialog);
    release(&sink->events);
    return hr;
}
