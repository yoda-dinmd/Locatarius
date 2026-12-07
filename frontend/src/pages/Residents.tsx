import { useEffect, useRef, useState } from "react";
import { ApiError } from "../api/client";
import {
  createResident,
  deactivateResident,
  fetchApartments,
  fetchResidents,
  updateResident,
  type ApartmentOption,
  type CreateResidentInput,
  type Resident,
  type UpdateResidentInput,
} from "../api/residents";
import type { SessionUser } from "../auth/auth";
import ConfirmResidentDeactivation from "../components/ConfirmResidentDeactivation";
import ResidentFormDialog, {
  type CreateResidentInput as DialogCreateInput,
  type UpdateResidentInput as DialogUpdateInput,
} from "../components/ResidentFormDialog";
import IssueLayout from "./IssueLayout";
import "../styles/Residents.css";

type ResidentsProps = {
  user: SessionUser;
  onUnauthorized?: () => void;
};

type FormDialogState =
  | { mode: "create" }
  | { mode: "edit"; resident: Resident }
  | null;

function EditIcon() {
  return (
    <svg aria-hidden="true" viewBox="0 0 20 20">
      <path d="M4 13.9V16h2.1l8.2-8.2-2.1-2.1L4 13.9Zm11.9-7.7a.7.7 0 0 0 0-1l-1.1-1.1a.7.7 0 0 0-1 0l-.9.9L15 7.1l.9-.9Z" />
    </svg>
  );
}

function DeleteIcon() {
  return (
    <svg aria-hidden="true" viewBox="0 0 20 20">
      <path d="M6.2 16.3h7.6l.7-9.5h-9l.7 9.5Zm5.5-11V4H8.3v1.3H4.7v1.5h10.6V5.3h-3.6Z" />
    </svg>
  );
}

function handleUnauthorized(
  error: unknown,
  onUnauthorized: (() => void) | undefined,
): boolean {
  if (!(error instanceof ApiError) || error.status !== 401) return false;

  onUnauthorized?.();
  return true;
}

export default function Residents({ user, onUnauthorized }: ResidentsProps) {
  const [residents, setResidents] = useState<Resident[]>([]);
  const [apartments, setApartments] = useState<ApartmentOption[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [loadFailed, setLoadFailed] = useState(false);
  const [formDialog, setFormDialog] = useState<FormDialogState>(null);
  const [residentToDeactivate, setResidentToDeactivate] =
    useState<Resident | null>(null);
  const editButtonRefs = useRef(new Map<string, HTMLButtonElement>());

  useEffect(() => {
    const controller = new AbortController();

    Promise.all([
      fetchResidents(controller.signal),
      fetchApartments(controller.signal),
    ])
      .then(([loadedResidents, loadedApartments]) => {
        setResidents(loadedResidents);
        setApartments(loadedApartments);
        setLoadFailed(false);
      })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) {
          handleUnauthorized(error, onUnauthorized);
          setLoadFailed(true);
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setIsLoading(false);
      });

    return () => controller.abort();
  }, [onUnauthorized]);

  function handleAddResident() {
    setFormDialog({ mode: "create" });
  }

  function handleEditResident(id: Resident["id"]) {
    const resident = residents.find((candidate) => candidate.id === id);
    if (resident) setFormDialog({ mode: "edit", resident });
  }

  function handleDeleteResident(id: Resident["id"]) {
    const resident = residents.find((candidate) => candidate.id === id);
    if (resident) setResidentToDeactivate(resident);
  }

  async function handleFormSubmit(
    values: DialogCreateInput | DialogUpdateInput,
  ): Promise<void> {
    try {
      if (formDialog?.mode === "edit") {
        const updated = await updateResident(
          formDialog.resident.id,
          values as UpdateResidentInput,
        );
        setResidents((current) =>
          current.map((resident) =>
            resident.id === updated.id ? updated : resident,
          ),
        );
        return;
      }

      const created = await createResident(values as CreateResidentInput);
      setResidents((current) => [...current, created]);
    } catch (error) {
      handleUnauthorized(error, onUnauthorized);
      throw error;
    }
  }

  async function handleDeactivate(): Promise<void> {
    if (!residentToDeactivate) return;
    const residentId = residentToDeactivate.id;

    try {
      await deactivateResident(residentId);
      setResidents((current) =>
        current.map((resident) =>
          resident.id === residentId
            ? { ...resident, isActive: false, status: "Inactiv" }
            : resident,
        ),
      );
      window.setTimeout(() => editButtonRefs.current.get(residentId)?.focus());
    } catch (error) {
      handleUnauthorized(error, onUnauthorized);
      throw error;
    }
  }

  const editedResident =
    formDialog?.mode === "edit" ? formDialog.resident : undefined;

  return (
    <IssueLayout user={user} activePage="residents">
        <section className="dashboard-content residents-content">
          <div className="residents-heading">
            <div>
              <p className="dashboard-eyebrow">Administrare</p>
              <h1>Locatari</h1>
              <p className="residents-intro">
                Gestionează locatarii și apartamentele din clădire.
              </p>
            </div>

            <button
              className="resident-add-button"
              type="button"
              onClick={handleAddResident}
              disabled={isLoading || loadFailed}
            >
              <span aria-hidden="true">+</span>
              Adaugă locatar
            </button>
          </div>

          {isLoading ? (
            <p className="residents-intro" role="status">
              Se încarcă locatarii…
            </p>
          ) : loadFailed ? (
            <p className="residents-intro" role="alert">
              Lista locatarilor nu a putut fi încărcată. Verificați conexiunea și
              autentificarea, apoi încercați din nou.
            </p>
          ) : (
          <section className="residents-card" aria-labelledby="residents-list-title">
            <div className="residents-card-header">
              <div>
                <h2 id="residents-list-title">Lista locatarilor</h2>
                <p>{residents.length} locatari înregistrați</p>
              </div>
            </div>

            {residents.length === 0 ? (
              <div className="residents-empty">
                <h3>Nu există locatari</h3>
                <p>Adaugă primul locatar pentru a începe administrarea.</p>
              </div>
            ) : (
              <div className="residents-table-scroll">
                <table className="residents-table">
                  <thead>
                    <tr>
                      <th scope="col">Nume</th>
                      <th scope="col">Apartament</th>
                      <th scope="col">Rol</th>
                      <th scope="col">Status</th>
                      <th scope="col" className="residents-actions-heading">
                        Acțiuni
                      </th>
                    </tr>
                  </thead>
                  <tbody>
                    {residents.map((resident) => (
                      <tr key={resident.id}>
                        <td>
                          <span className="resident-name">{resident.name}</span>
                        </td>
                        <td>{resident.apartment}</td>
                        <td>{resident.role}</td>
                        <td>
                          <span
                            className={`resident-status resident-status--${resident.status.toLowerCase()}`}
                          >
                            <span aria-hidden="true" />
                            {resident.status}
                          </span>
                        </td>
                        <td>
                          <div className="resident-actions">
                            <button
                              ref={(button) => {
                                if (button) editButtonRefs.current.set(resident.id, button);
                                else editButtonRefs.current.delete(resident.id);
                              }}
                              className="resident-action-button"
                              type="button"
                              onClick={() => handleEditResident(resident.id)}
                              aria-label={`Editează ${resident.name}`}
                            >
                              <EditIcon />
                              <span>Editează</span>
                            </button>
                            <button
                              className="resident-action-button resident-action-button--danger"
                              type="button"
                              onClick={() => handleDeleteResident(resident.id)}
                              aria-label={`Șterge ${resident.name}`}
                              disabled={!resident.isActive}
                            >
                              <DeleteIcon />
                              <span>Șterge</span>
                            </button>
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </section>
          )}
        </section>

        <ResidentFormDialog
          open={formDialog !== null}
          mode={formDialog?.mode ?? "create"}
          apartments={apartments}
          resident={
            editedResident
              ? {
                  firstName: editedResident.firstName,
                  lastName: editedResident.lastName,
                  email: editedResident.email,
                  apartmentId: editedResident.apartmentId,
                  isActive: editedResident.isActive,
                }
              : undefined
          }
          onSubmit={handleFormSubmit}
          onClose={() => setFormDialog(null)}
        />

        <ConfirmResidentDeactivation
          open={residentToDeactivate !== null}
          residentName={residentToDeactivate?.name ?? ""}
          onConfirm={handleDeactivate}
          onClose={() => setResidentToDeactivate(null)}
        />
    </IssueLayout>
  );
}
