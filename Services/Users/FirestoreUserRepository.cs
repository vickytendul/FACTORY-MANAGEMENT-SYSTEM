using FactoryManagementSystem.Entities;
using Google.Cloud.Firestore;

namespace FactoryManagementSystem.Services.Users
{
    /// The Firestore accounts, exactly as AuthController and UsersController
    /// have always read and written them - the Users collection, keyed by
    /// the employee code.
    ///
    /// Lifted out of those controllers unchanged so the two stores can be
    /// swapped under them. The one behaviour that is not carried over is the
    /// login-timing console logging, which belongs to the controller that
    /// serves the request rather than to a store.
    public sealed class FirestoreUserRepository : IUserRepository
    {
        private readonly FirestoreService _firestore;

        public FirestoreUserRepository(FirestoreService firestore)
        {
            _firestore = firestore;
        }

        /// The account for an employee code, as typed.
        ///
        /// Tried exactly first and then in capitals, because the code a
        /// person types is not reliably the code that was stored.
        ///
        /// Enrolling puts the code in capitals - EnrolmentService
        /// uppercases it, and the form it is typed into capitalises as
        /// well - so every self-enrolled account is GUL1534. The login
        /// box does neither. Somebody who sets a PIN on Monday and
        /// types "gul1534" on Tuesday was told their employee code or
        /// password was wrong, which is true of neither, and the only
        /// way out of it was to guess at the shift key.
        ///
        /// Firestore cannot compare without regard to case, so this
        /// asks twice rather than once. The second query only runs when
        /// the first found nothing, which is a failed login - and a
        /// failed login can afford one more read far better than a
        /// working account can afford to look deactivated.
        ///
        /// Exactly first, not capitals first, so an account created by
        /// hand in some other case keeps working the way it does today.
        /// The two cannot collide: if both exist they are two accounts
        /// with two PINs, and the exact one is the one asked for.
        public async Task<AppUser?> FindByUsernameAsync(string username)
        {
            var name = (username ?? string.Empty).Trim();
            if (name.Length == 0) return null;

            var found = await ExactlyAsync(name);
            if (found != null) return found;

            var capitals = name.ToUpperInvariant();
            return capitals == name ? null : await ExactlyAsync(capitals);
        }

        private async Task<AppUser?> ExactlyAsync(string name) =>
            (await ByFieldAsync(name))?.ConvertTo<AppUser>();

        private async Task<DocumentSnapshot?> ByFieldAsync(string name)
        {
            var snapshot = await _firestore.Users
                .WhereEqualTo(nameof(AppUser.Username), name)
                .Limit(1)
                .GetSnapshotAsync();

            return snapshot.Documents.FirstOrDefault();
        }

        /// The document to write to, found the way the reader finds it.
        ///
        /// The three writers below used to take Document(username) - the
        /// document ID - while the reader queries the Username FIELD and
        /// retries in capitals. Those are two different keys. Where they
        /// disagree, every write found no document, returned without
        /// doing anything, and said nothing: a role that will not change,
        /// a PIN that will not reset. It looks like the store ignoring
        /// you because that is exactly what it is doing.
        ///
        /// The ID is still tried first, because for every account the
        /// enrolment made the two ARE the same and that is one read
        /// rather than a query.
        private async Task<DocumentReference?> DocumentForAsync(string username)
        {
            var name = (username ?? string.Empty).Trim();
            if (name.Length == 0) return null;

            var byId = _firestore.Users.Document(name);
            if ((await byId.GetSnapshotAsync()).Exists) return byId;

            var byField = await ByFieldAsync(name);
            if (byField != null) return byField.Reference;

            var capitals = name.ToUpperInvariant();
            if (capitals == name) return null;
            return (await ByFieldAsync(capitals))?.Reference;
        }

        public async Task<List<AppUser>> GetAllAsync()
        {
            var snapshot = await _firestore.Users
                .OrderBy(nameof(AppUser.Username))
                .GetSnapshotAsync();
            return snapshot.Documents.Select(d => d.ConvertTo<AppUser>()).ToList();
        }

        public async Task<bool> AnyAsync()
        {
            var snapshot = await _firestore.Users.Limit(1).GetSnapshotAsync();
            return snapshot.Documents.Any();
        }

        public Task CreateAsync(AppUser user) =>
            _firestore.Users.Document(user.Username).SetAsync(user);

        public async Task SetPasswordHashAsync(string username, string passwordHash)
        {
            var doc = await DocumentForAsync(username);
            if (doc == null) return;
            await doc.UpdateAsync(nameof(AppUser.PasswordHash), passwordHash);
        }

        public async Task SetActiveAsync(string username, bool isActive)
        {
            var doc = await DocumentForAsync(username);
            if (doc == null) return;
            await doc.UpdateAsync(nameof(AppUser.IsActive), isActive);
        }

        public async Task SetRoleAsync(string username, string role)
        {
            var doc = await DocumentForAsync(username);
            if (doc == null) return;
            await doc.UpdateAsync(nameof(AppUser.Role), role);
        }
    }
}
