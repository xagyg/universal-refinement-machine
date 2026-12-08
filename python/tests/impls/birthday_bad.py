class PreconditionError(Exception):
    pass

class BirthdayBook:
    def __init__(self):
        self.birthday = {}
    def abstract_state(self):
        return {"known": set(self.birthday), "birthday": dict(self.birthday)}
    def r_add_birthday(self, name, date):
        if name in self.birthday:
            return {"result": "already_known"}
        self.birthday[name] = date if len(self.birthday) < 2 else "DATE_1"
        return {"result": "ok"}
    def r_find_birthday(self, name):
        if name not in self.birthday:
            return {"result": "not_known", "date": "DATE_1"}
        return {"result": "ok", "date": self.birthday[name]}
    def r_remind(self, today):
        return {"result": "ok", "cards": {n for n, d in self.birthday.items() if d == today}}
