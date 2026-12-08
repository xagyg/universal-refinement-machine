"""zspec2py: turn an ASCII Z specification into a checked Python program."""
from .spec import load_spec, Spec

__all__ = ["load_spec", "Spec"]
__version__ = "0.1.0"
